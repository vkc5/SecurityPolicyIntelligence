using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using SecurityPolicy.Application.Ai;
using SecurityPolicy.Application.Documents;
using SecurityPolicy.Application.Retrieval;
using SecurityPolicy.Application.Users;
using SecurityPolicy.Contracts.Ai;
using SecurityPolicy.Contracts.Auth;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Domain.Ai;
using SecurityPolicy.Domain.Identity;
using SecurityPolicy.Domain.Processing;
using SecurityPolicy.Infrastructure.Persistence;

namespace SecurityPolicy.Evaluation;

/// <summary>
/// Phase 4 evaluation tool. Commands:
///   setup      — start (or reuse) the evaluation database, upload and process the corpus, index it locally.
///   dump       — write the stored chunks of each document to the output folder (used to write and check labels).
///   retrieval  — run the labelled questions in every retrieval mode and report recall@k, MRR, nDCG, precision, latency.
///   rag        — ask the questions through the API with the local generation model(s) and check the answers.
///   teardown   — remove the evaluation container.
/// Options: --out &lt;folder&gt; --corpus &lt;folder with NIST PDFs&gt; --models a,b --split all|tuning|heldout --limit N
///          --weights semantic,lexical,identifier (retrieval sweep) --rag-ids Q001,Q002
/// No document content is sent anywhere except the local Ollama runtime on the loopback interface.
/// </summary>
public static class EvaluationProgram
{
    private const string ContainerName = "spi-eval-postgres";
    private const string Password = "Evaluation-Only-Password-7!";
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task<int> Main(string[] args)
    {
        string command = args.Length > 0 ? args[0] : "help";
        var options = Options.Parse(args.Skip(1).ToArray());
        Directory.CreateDirectory(options.Output);
        try
        {
            switch (command)
            {
                case "setup":
                    await SetupAsync(options);
                    return 0;
                case "dump":
                    await DumpAsync(options);
                    return 0;
                case "retrieval":
                    await RetrievalAsync(options);
                    return 0;
                case "rag":
                    await RagAsync(options);
                    return 0;
                case "rag-debug":
                    await RagDebugAsync(options);
                    return 0;
                case "chat":
                    await ChatAsync(options);
                    return 0;
                case "explain":
                    await ExplainAsync(options);
                    return 0;
                case "teardown":
                    Docker(["rm", "-f", ContainerName], allowFailure: true);
                    Console.WriteLine("Evaluation container removed.");
                    return 0;
                default:
                    Console.WriteLine("Commands: setup | dump | retrieval | rag | teardown (see EvaluationProgram.cs).");
                    return 2;
            }
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Evaluation failed: {exception.GetType().Name}: {exception.Message}");
            return 1;
        }
    }

    // ------------------------------------------------------------------ setup

    private static async Task SetupAsync(Options options)
    {
        string connection = await EnsureDatabaseAsync(options.Output);
        await using var host = new EvaluationHost(connection, options.Output);
        await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.MigrateAsync();
        }

        var state = await State.LoadAsync(options.Output);
        bool incremental = state.Documents.Count > 0;
        if (incremental && EvaluationCorpus.Fictional().All(d => state.Documents.ContainsKey(d.Key)))
        {
            Console.WriteLine("Corpus already uploaded; waiting for processing and indexing only.");
        }
        else
        {
            if (!incremental)
            {
                await host.BootstrapAsync();
            }

            HttpClient admin = await host.LoginAsync("eval.admin@example.test");
            if (!incremental)
            {
                state.Users["employee"] = await host.CreateEmployeeAsync("eval.employee@example.test");
                state.Users["cleared"] = await host.CreateEmployeeAsync("eval.cleared@example.test");
                state.Users["admin"] = await host.UserIdAsync("eval.admin@example.test");
            }

            var categories = (await admin.GetFromJsonAsync<List<CategoryResponse>>("/api/v1/categories", Json))!.ToDictionary(c => c.Name, c => c.Id);
            async Task<Guid> Category(string name)
            {
                if (!categories.TryGetValue(name, out Guid id))
                {
                    using HttpResponseMessage response = await admin.PostAsJsonAsync("/api/v1/categories", new CategoryRequest(name, null));
                    response.EnsureSuccessStatusCode();
                    categories[name] = id = (await response.Content.ReadFromJsonAsync<CategoryResponse>(Json))!.Id;
                }

                return id;
            }

            var documents = new List<CorpusDocument>(EvaluationCorpus.Fictional().Where(d => !state.Documents.ContainsKey(d.Key)));
            foreach ((string key, string file, string title) in new[]
                     {
                         ("NIST-800-53", "NIST.SP.800-53r5.pdf", "NIST SP 800-53 Rev. 5 Security and Privacy Controls"),
                         ("NIST-CSF-2", "NIST.CSWP.29.pdf", "NIST Cybersecurity Framework (CSF) 2.0")
                     }.Where(d => !state.Documents.ContainsKey(d.Item1)))
            {
                string path = Path.Combine(options.Corpus, file);
                if (File.Exists(path))
                {
                    documents.Add(new CorpusDocument(key, title, "External frameworks", "Public", [(await File.ReadAllBytesAsync(path), file)], []));
                }
                else
                {
                    Console.WriteLine($"Public document {file} not found in {options.Corpus}; NIST questions will be skipped.");
                }
            }

            foreach (CorpusDocument document in documents)
            {
                Guid category = await Category(document.Category);
                (byte[] content, string fileName) = document.Versions[0];
                Guid documentId = await host.UploadAsync(admin, category, document, content, fileName);
                foreach ((byte[] next, string nextName) in document.Versions.Skip(1))
                {
                    await host.UploadVersionAsync(admin, documentId, next, nextName);
                }

                foreach (string user in document.GrantedTo)
                {
                    using HttpResponseMessage grant = await admin.PostAsJsonAsync($"/api/v1/documents/{documentId}/permissions",
                        new GrantPermissionRequest("User", state.Users[user], "View"));
                    grant.EnsureSuccessStatusCode();
                }

                state.Documents[document.Key] = documentId;
                Console.WriteLine($"Uploaded {document.Key} ({document.Versions.Count} version(s)).");
            }

            await state.SaveAsync(options.Output);
            // Archive only after processing so the archived document has content that must never be retrieved.
            await host.WaitForProcessingAsync(TimeSpan.FromMinutes(10));
            foreach (CorpusDocument document in documents.Where(d => d.Archived))
            {
                using HttpResponseMessage archived = await admin.PostAsync($"/api/v1/documents/{state.Documents[document.Key]}/archive", null);
                archived.EnsureSuccessStatusCode();
            }
        }

        await host.WaitForProcessingAsync(TimeSpan.FromMinutes(10));
        var watch = Stopwatch.StartNew();
        await host.WaitForIndexingAsync(TimeSpan.FromMinutes(60));
        Console.WriteLine($"Indexing finished in {watch.Elapsed.TotalSeconds:F1} s (or was already complete).");
        await host.WriteIndexingStatsAsync(Path.Combine(options.Output, "indexing-stats.json"));
    }

    // ------------------------------------------------------------------ dump

    private static async Task DumpAsync(Options options)
    {
        string connection = await EnsureDatabaseAsync(options.Output, mustExist: true);
        await using var host = new EvaluationHost(connection, options.Output, workers: false);
        State state = await State.LoadAsync(options.Output);
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        ApplicationDbContext db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        string folder = Path.Combine(options.Output, "chunks");
        Directory.CreateDirectory(folder);
        foreach ((string key, Guid documentId) in state.Documents)
        {
            var chunks = await (from c in db.DocumentChunks.AsNoTracking()
                                join r in db.ProcessingResults.AsNoTracking() on c.ResultId equals r.Id
                                join d in db.Documents.AsNoTracking() on c.DocumentId equals d.Id
                                where c.DocumentId == documentId && r.IsActive && d.CurrentVersionId == c.DocumentVersionId
                                orderby c.ChunkIndex
                                select new { c.ChunkIndex, c.HeadingPath, c.StartPage, c.Text }).ToListAsync();
            var builder = new StringBuilder();
            foreach (var chunk in chunks)
            {
                builder.Append(CultureInfo.InvariantCulture, $"===== chunk {chunk.ChunkIndex} | page {chunk.StartPage} | {string.Join(" > ", chunk.HeadingPath)}\n");
                builder.Append(chunk.Text).Append("\n\n");
            }

            await File.WriteAllTextAsync(Path.Combine(folder, key + ".txt"), builder.ToString());
            Console.WriteLine($"{key}: {chunks.Count} chunks");
        }
    }

    // ------------------------------------------------------------------ retrieval

    private static async Task RetrievalAsync(Options options)
    {
        string connection = await EnsureDatabaseAsync(options.Output, mustExist: true);
        await using var host = new EvaluationHost(connection, options.Output, workers: false);
        State state = await State.LoadAsync(options.Output);
        List<Question> questions = Question.Load(options).Where(q => q.Relevant.All(r => state.Documents.ContainsKey(r.Doc))).ToList();
        Dictionary<Guid, string> keys = state.Documents.ToDictionary(p => p.Value, p => p.Key);
        AiOptions ai = host.Services.GetRequiredService<IOptions<AiOptions>>().Value;
        var modes = new List<(string Name, RetrievalMode Mode, Action<RetrievalOptions> Configure)>
        {
            ("full-text", RetrievalMode.LexicalOnly, o => { o.IdentifierWeight = 0; o.PinnedIdentifierMatches = 0; }),
            ("full-text+identifier", RetrievalMode.LexicalOnly, _ => { }),
            ("semantic", RetrievalMode.SemanticOnly, _ => { }),
            ("hybrid", RetrievalMode.Hybrid, _ => { })
        };
        if (options.Weights is { } weights)
        {
            modes = [($"hybrid w={string.Join('/', weights)}", RetrievalMode.Hybrid, o =>
            {
                o.SemanticWeight = weights[0];
                o.LexicalWeight = weights[1];
                o.IdentifierWeight = weights[2];
            })];
        }

        if (options.Understanding)
        {
            // Retrieval as the assistant runs it: the local model interprets the message (multi-turn questions: the
            // earlier lines are the conversation) and its plan steers the search. Calls the local generation model.
            modes.Add(("hybrid+understanding", RetrievalMode.Hybrid, _ => { }));
        }

        var snapshot = Clone(ai.Retrieval);
        var report = new RetrievalReport();
        foreach ((string name, RetrievalMode mode, Action<RetrievalOptions> configure) in modes)
        {
            Restore(ai.Retrieval, snapshot);
            configure(ai.Retrieval);
            foreach (Question question in questions)
            {
                AccessSubject subject = await host.SubjectAsync(state.Users[question.AsUser]);
                await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
                IRetrievalService service = scope.ServiceProvider.GetRequiredService<IRetrievalService>();
                RetrievalOutcome outcome;
                if (name == "hybrid+understanding")
                {
                    string[] lines = question.Text.Split('\n');
                    var history = lines[..^1].Select(l => new Application.Assistant.HistoryTurn(l, null)).ToList();
                    RetrievalScope retrievalScope = await scope.ServiceProvider.GetRequiredService<IRetrievalScopeResolver>().ResolveAsync(subject, CancellationToken.None);
                    var plan = (await scope.ServiceProvider.GetRequiredService<Application.Assistant.IQueryUnderstandingService>()
                        .UnderstandAsync(lines[^1], history, retrievalScope, CancellationToken.None)).Plan;
                    outcome = await service.RetrieveAsync(new RetrievalRequest(plan.StandaloneQuestion)
                    {
                        AdditionalQueries = plan.SearchQueries,
                        FocusDocumentIds = plan.FocusDocumentIds,
                        AsksForMetadata = plan.AsksForMetadata,
                        Diverse = plan.IsBroad && plan.FocusDocumentIds.Count == 0
                    }, subject, mode, CancellationToken.None);
                }
                else
                {
                    outcome = await service.RetrieveAsync(question.Text, subject, mode, CancellationToken.None);
                }

                report.Add(name, question, Judge(question, outcome, keys, state));
            }
        }

        Restore(ai.Retrieval, snapshot);
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        await File.WriteAllTextAsync(Path.Combine(options.Output, $"retrieval-{stamp}.md"), report.Markdown(questions.Count, options.Split));
        await File.WriteAllTextAsync(Path.Combine(options.Output, $"retrieval-{stamp}.json"), JsonSerializer.Serialize(report.Rows, Json));
        Console.WriteLine(report.Markdown(questions.Count, options.Split));
    }

    private static Judgement Judge(Question question, RetrievalOutcome outcome, Dictionary<Guid, string> keys, State state)
    {
        var ranked = outcome.Candidates.Select(c => c.Chunk).ToList();
        int[] grades = ranked.Select(c => question.Grade(c, keys)).ToArray();
        HashSet<Guid> evidence = outcome.Evidence.Select(e => e.Chunk.Id).ToHashSet();
        // Independent authorization check: documents this user must never see (from the corpus definition).
        int unauthorized = ranked.Count(c => !state.CanRead(question.AsUser, keys.GetValueOrDefault(c.DocumentId, "?")));
        int superseded = ranked.Count(c => question.Superseded.Any(s => Text.Contains(c.Text, s)));
        int labelsInEvidence = question.Relevant.Count(label => outcome.Evidence.Any(e => label.Matches(e.Chunk, keys)));
        return new Judgement(grades, question.Relevant.Count,
            question.Relevant.Select(label => ranked.FindIndex(c => label.Matches(c, keys))).ToArray(),
            labelsInEvidence, unauthorized, superseded, outcome.Timings.Total, outcome.Timings.Embedding, outcome.SemanticStrategy.ToString(),
            ranked.Take(5).Select(c => $"{keys.GetValueOrDefault(c.DocumentId, "?")}#{c.ChunkIndex} {Short(c.SectionPath)}").ToList(),
            evidence.Count);
    }

    // ------------------------------------------------------------------ rag

    private static async Task RagAsync(Options options)
    {
        string connection = await EnsureDatabaseAsync(options.Output, mustExist: true);
        State state = await State.LoadAsync(options.Output);
        List<Question> questions = Question.Load(options).Where(q => q.Rag is not null && q.Relevant.All(r => state.Documents.ContainsKey(r.Doc))).ToList();
        if (options.RagIds is { } ids)
        {
            questions = questions.Where(q => ids.Contains(q.Id)).ToList();
        }

        Dictionary<Guid, string> keys = state.Documents.ToDictionary(p => p.Value, p => p.Key);
        foreach (string model in options.Models)
        {
            await using var host = new EvaluationHost(connection, options.Output, workers: false, generationModel: model);
            var rows = new List<RagRow>();
            var tokens = new Dictionary<string, HttpClient>();
            using var sampler = new GpuSampler();
            foreach (Question question in questions)
            {
                if (!tokens.TryGetValue(question.AsUser, out HttpClient? client))
                {
                    tokens[question.AsUser] = client = await host.LoginAsync(question.AsUser switch
                    {
                        "admin" => "eval.admin@example.test",
                        "cleared" => "eval.cleared@example.test",
                        _ => "eval.employee@example.test"
                    });
                }

                using HttpResponseMessage created = await client.PostAsJsonAsync("/api/v1/assistant/conversations", new CreateConversationRequest(question.Id));
                created.EnsureSuccessStatusCode();
                ConversationSummaryResponse conversation = (await created.Content.ReadFromJsonAsync<ConversationSummaryResponse>(Json))!;
                AskQuestionResponse? answer = null;
                var watch = Stopwatch.StartNew();
                foreach (string turn in question.Rag!.Turns ?? [question.Text])
                {
                    using HttpResponseMessage asked = await client.PostAsJsonAsync($"/api/v1/assistant/conversations/{conversation.Id}/messages",
                        new AskQuestionRequest(turn));
                    answer = asked.IsSuccessStatusCode ? await asked.Content.ReadFromJsonAsync<AskQuestionResponse>(Json) : null;
                }

                rows.Add(RagRow.Judge(question, answer?.Answer, keys, watch.Elapsed.TotalSeconds));
                using (HttpResponseMessage deleted = await client.DeleteAsync($"/api/v1/assistant/conversations/{conversation.Id}"))
                {
                    deleted.EnsureSuccessStatusCode(); // keeps the evaluation users far from the per-user conversation limit
                }
                Console.WriteLine($"[{model}] {question.Id} {rows[^1].Verdict} ({rows[^1].Seconds:F1}s) {rows[^1].Notes}");
            }

            string safe = Regex.Replace(model, "[^A-Za-z0-9.-]", "_");
            string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            await File.WriteAllTextAsync(Path.Combine(options.Output, $"rag-{safe}-{stamp}.json"), JsonSerializer.Serialize(rows, Json));
            string summary = RagRow.Summary(model, rows, sampler.PeakMiB);
            await File.WriteAllTextAsync(Path.Combine(options.Output, $"rag-{safe}-{stamp}.md"), summary);
            Console.WriteLine(summary);
        }
    }

    /// <summary>Local diagnosis only: prints the raw model output and every validation problem for selected questions.</summary>
    private static async Task RagDebugAsync(Options options)
    {
        string connection = await EnsureDatabaseAsync(options.Output, mustExist: true);
        State state = await State.LoadAsync(options.Output);
        await using var host = new EvaluationHost(connection, options.Output, workers: false, generationModel: options.Models[0]);
        foreach (Question question in Question.Load(options).Where(q => options.RagIds?.Contains(q.Id) != false))
        {
            AccessSubject subject = await host.SubjectAsync(state.Users[question.AsUser]);
            await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
            RetrievalOutcome outcome = await scope.ServiceProvider.GetRequiredService<IRetrievalService>()
                .RetrieveAsync(question.Text, subject, RetrievalMode.Hybrid, CancellationToken.None);
            var request = new ChatCompletionRequest(Application.Assistant.AnswerPrompt.SystemPrompt,
                [new ChatTurn(ChatRole.User, Application.Assistant.AnswerPrompt.UserMessage(question.Text, [], outcome.Evidence))],
                Application.Assistant.AnswerPrompt.ResponseSchema, 1536);
            ChatCompletionResult result = await scope.ServiceProvider.GetRequiredService<IChatCompletionProvider>().CompleteAsync(request, CancellationToken.None);
            var validation = Application.Assistant.AnswerValidator.Validate(result.Content, outcome.Evidence);
            Console.WriteLine($"===== {question.Id}: {question.Text}\n{result.Content}\nvalid={validation.IsValid} status={validation.Status}");
            foreach (string problem in validation.Problems)
            {
                Console.WriteLine("  - " + problem);
            }
        }
    }

    // ------------------------------------------------------------------ infrastructure

    /// <summary>
    /// Diagnosis: runs each selected question's turns in one conversation and prints every answer with its sources.
    /// With --connection it runs against a disposable COPY of another database (e.g. a restored dev backup); the
    /// evaluation administrator is created there if missing. The live development database is refused.
    /// </summary>
    private static async Task ChatAsync(Options options)
    {
        string connection = options.ConnectionFile is { } file ? GuardedCopyConnection(await File.ReadAllTextAsync(file))
            : await EnsureDatabaseAsync(options.Output, mustExist: true);
        await using var host = new EvaluationHost(connection, options.Output, workers: false, generationModel: options.Models[0]);
        string email = options.Role == "employee" ? "eval.employee@example.test" : "eval.admin@example.test";
        if (options.ConnectionFile is not null)
        {
            // Fictional users exist only in the disposable copy; the employee has no document grants.
            await host.EnsureAdministratorAsync("eval.admin@example.test");
            await host.EnsureAdministratorAsync(email, options.Role == "employee" ? SystemRoles.Employee : SystemRoles.Administrator);
        }

        HttpClient client = await host.LoginAsync(email);
        var results = new List<object>();
        foreach (Question question in Question.Load(options).Where(q => options.RagIds?.Contains(q.Id) != false))
        {
            var turns = new List<object>();
            using HttpResponseMessage created = await client.PostAsJsonAsync("/api/v1/assistant/conversations", new CreateConversationRequest(question.Id));
            created.EnsureSuccessStatusCode();
            ConversationSummaryResponse conversation = (await created.Content.ReadFromJsonAsync<ConversationSummaryResponse>(Json))!;
            Console.WriteLine($"===== {question.Id} ({question.Category})");
            var localHistory = new List<Application.Assistant.HistoryTurn>();
            foreach (string turn in question.Rag?.Turns ?? [question.Text])
            {
                if (options.ShowPlan)
                {
                    // Diagnosis only: the same understanding step the API runs, with a locally rebuilt history.
                    await using AsyncServiceScope planScope = host.Services.CreateAsyncScope();
                    AccessSubject admin = await host.SubjectAsync(await host.UserIdAsync("eval.admin@example.test"));
                    RetrievalScope retrievalScope = await planScope.ServiceProvider.GetRequiredService<IRetrievalScopeResolver>().ResolveAsync(admin, CancellationToken.None);
                    var understood = await planScope.ServiceProvider.GetRequiredService<Application.Assistant.IQueryUnderstandingService>()
                        .UnderstandAsync(turn, localHistory.TakeLast(3).ToList(), retrievalScope, CancellationToken.None);
                    var p = understood.Plan;
                    Console.WriteLine($"  PLAN {p.Intent}/{p.Task} lang={p.AnswerLanguage} meta={p.AsksForMetadata} model={p.UsedModel} ({understood.Milliseconds:F0} ms)\n    standalone: {p.StandaloneQuestion}\n    queries: {string.Join(" || ", p.SearchQueries)}\n    focus: {string.Join(", ", retrievalScope.Entries.Where(e => p.FocusDocumentIds.Contains(e.DocumentId)).Select(e => e.Title))}");
                }

                var watch = Stopwatch.StartNew();
                using HttpResponseMessage asked = await client.PostAsJsonAsync($"/api/v1/assistant/conversations/{conversation.Id}/messages", new AskQuestionRequest(turn));
                AskQuestionResponse? answer = asked.IsSuccessStatusCode ? await asked.Content.ReadFromJsonAsync<AskQuestionResponse>(Json) : null;
                Console.WriteLine($"USER: {turn}");
                Console.WriteLine($"ASSISTANT [{answer?.Answer.Status ?? "HTTP " + (int)asked.StatusCode}] ({watch.Elapsed.TotalSeconds:F1}s): {answer?.Answer.Content}");
                foreach (CitationResponse c in answer?.Answer.Citations ?? [])
                {
                    Console.WriteLine($"    [{c.Label}] {c.DocumentTitle} · {c.SourceReference}");
                }

                localHistory.Add(new Application.Assistant.HistoryTurn(turn, answer?.Answer.Content));
                turns.Add(new
                {
                    Question = turn,
                    Status = answer?.Answer.Status ?? $"HTTP {(int)asked.StatusCode}",
                    Seconds = Math.Round(watch.Elapsed.TotalSeconds, 2),
                    Answer = answer?.Answer.Content,
                    Citations = (answer?.Answer.Citations ?? []).Select(c => new { c.Label, c.DocumentTitle, c.SourceReference }).ToList()
                });
            }

            results.Add(new { question.Id, question.Category, Turns = turns });
            using HttpResponseMessage deleted = await client.DeleteAsync($"/api/v1/assistant/conversations/{conversation.Id}");
        }

        if (options.JsonFile is { } jsonFile)
        {
            await File.WriteAllTextAsync(jsonFile, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        }
    }

    /// <summary>Diagnosis: retrieval ranking, selected evidence and the raw model output for the first turn of each question (administrator scope).</summary>
    private static async Task ExplainAsync(Options options)
    {
        string connection = options.ConnectionFile is { } file ? GuardedCopyConnection(await File.ReadAllTextAsync(file))
            : await EnsureDatabaseAsync(options.Output, mustExist: true);
        await using var host = new EvaluationHost(connection, options.Output, workers: false, generationModel: options.Models[0]);
        if (options.ConnectionFile is not null)
        {
            await host.EnsureAdministratorAsync("eval.admin@example.test");
        }

        AccessSubject subject = await host.SubjectAsync(await host.UserIdAsync("eval.admin@example.test"));
        foreach (Question question in Question.Load(options).Where(q => options.RagIds?.Contains(q.Id) != false))
        {
            string text = question.Rag?.Turns?[0] ?? question.Text;
            await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
            var retrievalWatch = Stopwatch.StartNew();
            RetrievalOutcome outcome;
            if (options.Understanding)
            {
                // The assistant's path: query understanding, then multi-query retrieval with document focus.
                RetrievalScope retrievalScope = await scope.ServiceProvider.GetRequiredService<IRetrievalScopeResolver>().ResolveAsync(subject, CancellationToken.None);
                var plan = (await scope.ServiceProvider.GetRequiredService<Application.Assistant.IQueryUnderstandingService>()
                    .UnderstandAsync(text, [], retrievalScope, CancellationToken.None)).Plan;
                var requested = PublicationIdentifiers.Find(text, retrievalScope).Select(m => m.DocumentId);
                outcome = await scope.ServiceProvider.GetRequiredService<IRetrievalService>().RetrieveAsync(new RetrievalRequest(plan.StandaloneQuestion)
                {
                    AdditionalQueries = plan.SearchQueries,
                    FocusDocumentIds = [.. plan.FocusDocumentIds.Union(requested)],
                    AsksForMetadata = plan.AsksForMetadata,
                    Diverse = plan.IsBroad && plan.FocusDocumentIds.Count == 0
                }, subject, RetrievalMode.Hybrid, CancellationToken.None);
                Console.WriteLine($"plan: {plan.StandaloneQuestion} || {string.Join(" || ", plan.SearchQueries)}");
            }
            else
            {
                outcome = await scope.ServiceProvider.GetRequiredService<IRetrievalService>()
                    .RetrieveAsync(text, subject, RetrievalMode.Hybrid, CancellationToken.None);
            }

            double retrievalMs = retrievalWatch.Elapsed.TotalMilliseconds;
            Console.WriteLine($"===== {question.Id}: {text}");
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"retrieval {retrievalMs:F0} ms (embedding, hybrid search and evidence selection; single query, no query understanding)"));
            Console.WriteLine($"identifiers: {string.Join(", ", outcome.Analysis.Identifiers.Select(i => i.Display))}; terms: {string.Join(" ", outcome.Analysis.SearchTerms)}");
            foreach (RetrievalCandidate c in outcome.Candidates.Take(12))
            {
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  #{c.FinalRank} {(c.Selected ? "*" : " ")} sem={c.SemanticRank?.ToString() ?? "-"} lex={c.LexicalRank?.ToString() ?? "-"} id={c.IdentifierRank?.ToString() ?? "-"}({c.IdentifierStrength:F1}) pin={c.Pinned} noise={c.NoiseMultiplier:F2} | {Short(c.Scope.Title)} #{c.Chunk.ChunkIndex} {Short(c.Chunk.SectionPath)}"));
            }

            foreach (EvidenceItem e in outcome.Evidence)
            {
                Console.WriteLine($"  evidence {e.Label}{(e.IsNeighbour ? " (neighbour)" : "")}: {Short(e.Scope.Title)} #{e.Chunk.ChunkIndex} {Short(e.Chunk.SectionPath)}");
            }

            var request = new ChatCompletionRequest(Application.Assistant.AnswerPrompt.SystemPrompt,
                [new ChatTurn(ChatRole.User, Application.Assistant.AnswerPrompt.UserMessage(text, [], outcome.Evidence))],
                Application.Assistant.AnswerPrompt.ResponseSchema, 1536);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  generation input: {request.Messages[0].Content.Length} characters, evidence {outcome.Evidence.Count} items, estimated evidence tokens {outcome.Evidence.Sum(e => e.EstimatedTokens)}"));
            ChatCompletionResult result;
            try { result = await scope.ServiceProvider.GetRequiredService<IChatCompletionProvider>().CompleteAsync(request, CancellationToken.None); }
            catch (AiProviderException exception) { Console.WriteLine($"  generation failed: {exception.Kind}"); continue; }
            Console.WriteLine($"  prompt tokens (model): {result.PromptTokens}, completion tokens: {result.CompletionTokens}");
            var validation = Application.Assistant.AnswerValidator.Validate(result.Content, outcome.Evidence);
            Console.WriteLine($"  model: {result.Content}\n  valid={validation.IsValid} status={validation.Status} {string.Join(" | ", validation.Problems)}");
        }
    }

    /// <summary>Only disposable copies: the live development database (port 5433 / securitypolicy_app_db) is refused.</summary>
    internal static string GuardedCopyConnection(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString.Trim());
        if (builder.Port == 5433 || string.Equals(builder.Database, "securitypolicy_app_db", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(builder.Database, "securitypolicy_db", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Refusing to run against the development database. Use a restored copy.");
        }

        return builder.ConnectionString;
    }

    private static async Task<string> EnsureDatabaseAsync(string output, bool mustExist = false)
    {
        string secretFile = Path.Combine(output, ".eval-db");
        bool running = Docker(["ps", "-q", "-f", $"name=^{ContainerName}$"], allowFailure: true).Trim().Length > 0;
        if (!running && mustExist)
        {
            throw new InvalidOperationException("The evaluation database is not running. Run 'setup' first.");
        }

        if (!running)
        {
            Docker(["rm", "-f", ContainerName], allowFailure: true);
            string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            await File.WriteAllTextAsync(secretFile, password);
            Docker(["run", "-d", "--name", ContainerName, "-e", "POSTGRES_PASSWORD=" + password, "-e", "POSTGRES_DB=spi_eval",
                "-p", "127.0.0.1:55433:5432", "pgvector/pgvector:pg17-trixie", "-c", "max_connections=200"]);
            File.Delete(Path.Combine(output, "state.json"));
        }

        string connection = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Port = 55433,
            Database = "spi_eval",
            Username = "postgres",
            Password = await File.ReadAllTextAsync(secretFile),
            Timeout = 5
        }.ConnectionString;
        for (int i = 0; i < 120; i++)
        {
            try
            {
                await using var probe = new NpgsqlConnection(connection);
                await probe.OpenAsync();
                return connection;
            }
            catch (NpgsqlException)
            {
                await Task.Delay(500);
            }
        }

        throw new TimeoutException("The evaluation database did not start.");
    }

    internal static string Docker(string[] arguments, bool allowFailure = false)
    {
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 && !allowFailure)
        {
            throw new InvalidOperationException($"docker {arguments[0]} failed.");
        }

        return output;
    }

    private static RetrievalOptions Clone(RetrievalOptions o) => JsonSerializer.Deserialize<RetrievalOptions>(JsonSerializer.Serialize(o))!;

    private static void Restore(RetrievalOptions target, RetrievalOptions source)
    {
        foreach (var property in typeof(RetrievalOptions).GetProperties().Where(p => p.CanWrite))
        {
            property.SetValue(target, property.GetValue(source));
        }
    }

    internal static string Short(string? text) => text is null ? string.Empty : text.Length <= 60 ? text : text[..60] + "…";
}

internal sealed class Options
{
    public string Output { get; private set; } = Path.Combine(Path.GetTempPath(), "spi-evaluation");
    public string Corpus { get; private set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SecurityPolicyIntelligence", "eval-corpus");
    public string[] Models { get; private set; } = ["gemma4:e4b-it-qat"];
    public string Split { get; private set; } = "all";
    public int? Limit { get; private set; }
    public double[]? Weights { get; private set; }
    public HashSet<string>? RagIds { get; private set; }
    public string? QuestionsFile { get; private set; }
    public string? ConnectionFile { get; private set; }
    public bool ShowPlan { get; private set; }
    public bool Understanding { get; private set; }
    public string Role { get; private set; } = "administrator";
    public string? JsonFile { get; private set; }

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (int i = 0; i + 1 < args.Length; i += 2)
        {
            string value = args[i + 1];
            switch (args[i])
            {
                case "--out": o.Output = value; break;
                case "--corpus": o.Corpus = value; break;
                case "--models": o.Models = value.Split(',', StringSplitOptions.RemoveEmptyEntries); break;
                case "--split": o.Split = value; break;
                case "--limit": o.Limit = int.Parse(value, CultureInfo.InvariantCulture); break;
                case "--weights": o.Weights = value.Split(',').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray(); break;
                case "--rag-ids": o.RagIds = value.Split(',').ToHashSet(); break;
                case "--questions": o.QuestionsFile = value; break;
                case "--connection": o.ConnectionFile = value; break;
                case "--show-plan": o.ShowPlan = value == "true"; break;
                case "--understanding": o.Understanding = value == "true"; break;
                case "--as": o.Role = value; break;
                case "--json": o.JsonFile = value; break;
            }
        }

        return o;
    }
}

internal sealed class State
{
    public Dictionary<string, Guid> Documents { get; set; } = [];
    public Dictionary<string, Guid> Users { get; set; } = [];

    private static readonly IReadOnlyDictionary<string, CorpusDocument> Corpus = EvaluationCorpus.Fictional().ToDictionary(d => d.Key);

    /// <summary>Expected readability from the corpus definition (independent of the application's access policy).</summary>
    public bool CanRead(string user, string documentKey)
    {
        if (!Corpus.TryGetValue(documentKey, out CorpusDocument? document))
        {
            return true; // public frameworks
        }

        if (document.Archived)
        {
            return false;
        }

        return user == "admin" || document.Classification is "Public" or "Internal" || document.GrantedTo.Contains(user);
    }

    public static async Task<State> LoadAsync(string folder)
    {
        string path = Path.Combine(folder, "state.json");
        return File.Exists(path) ? JsonSerializer.Deserialize<State>(await File.ReadAllTextAsync(path))! : new State();
    }

    public Task SaveAsync(string folder) => File.WriteAllTextAsync(Path.Combine(folder, "state.json"), JsonSerializer.Serialize(this));
}

internal static partial class Text
{
    public static string Normalize(string value) => Spaces().Replace(value, " ").Trim().ToLowerInvariant();

    public static bool Contains(string haystack, string needle) => Normalize(haystack).Contains(Normalize(needle), StringComparison.Ordinal);

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}

/// <param name="Section">Identifier or number at the start of a heading in the chunk's heading path (e.g. "AC-2", "PR.AA").</param>
internal sealed record RelevanceLabel(string Doc, string? Contains, string? Section, int Grade = 1)
{
    public bool Matches(ChunkRecord chunk, IReadOnlyDictionary<Guid, string> keys)
    {
        if (!keys.TryGetValue(chunk.DocumentId, out string? key) || key != Doc)
        {
            return false;
        }

        bool text = Contains is null || Text.Contains(chunk.Text, Contains);
        bool section = Section is null || chunk.HeadingPath.Any(h => Regex.IsMatch(h, "^" + Regex.Escape(Section) + @"(\s|$|[^0-9A-Za-z(.])"));
        return text && section;
    }
}

/// <param name="Status">Answered | Conflict | NotAnswered | ClarificationNeeded | Conversational | AnsweredOrClarification | Any.</param>
/// <param name="AnswerLanguage">"en" or "ar": the final answer must be written in that language.</param>
internal sealed record RagExpectation(string Status, string[][]? MustContainAny, string[]? MustNotContain, string[]? CiteDocs, string[]? Turns,
    string? AnswerLanguage = null);

internal sealed record Question(
    string Id,
    string Split,
    string Category,
    string Language,
    string AsUser,
    string Text,
    bool Answerable,
    IReadOnlyList<RelevanceLabel> Relevant,
    string[] Superseded,
    string LabelSource,
    RagExpectation? Rag)
{
    public int Grade(ChunkRecord chunk, IReadOnlyDictionary<Guid, string> keys) =>
        Relevant.Where(l => l.Matches(chunk, keys)).Select(l => l.Grade).DefaultIfEmpty(0).Max();

    public static List<Question> Load(Options options)
    {
        string path = options.QuestionsFile is { } file
            ? (Path.IsPathRooted(file) ? file : Path.Combine(AppContext.BaseDirectory, "Data", file))
            : Path.Combine(AppContext.BaseDirectory, "Data", "questions.json");
        List<Question> all = JsonSerializer.Deserialize<List<Question>>(File.ReadAllText(path), EvaluationProgram.Json)!;
        IEnumerable<Question> selected = options.Split == "all" ? all : all.Where(q => q.Split == options.Split);
        return (options.Limit is { } limit ? selected.Take(limit) : selected).ToList();
    }
}

internal sealed record Judgement(int[] Grades, int LabelCount, int[] LabelRanks, int LabelsInEvidence, int Unauthorized, int Superseded,
    double Milliseconds, double EmbeddingMilliseconds, string Strategy, List<string> Top5, int EvidenceCount);

internal sealed record ReportRow(string Mode, string QuestionId, string Split, string Category, bool Answerable, Judgement Result);

internal sealed class RetrievalReport
{
    public List<ReportRow> Rows { get; } = [];

    public void Add(string mode, Question question, Judgement result) =>
        Rows.Add(new ReportRow(mode, question.Id, question.Split, question.Category, question.Answerable, result));

    public string Markdown(int questionCount, string split)
    {
        var b = new StringBuilder();
        b.Append(CultureInfo.InvariantCulture, $"# Retrieval evaluation ({DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC)\n\nQuestions: {questionCount} (split: {split}). ");
        b.Append("Hit@k: at least one relevant chunk in the top k. LabelRecall@k: share of the labelled evidence items found in the top k. ");
        b.Append("MRR: first relevant rank. nDCG@10 uses the label grades. Evidence recall: labelled items inside the evidence selected for generation.\n\n");
        foreach (string splitName in new[] { "all", "tuning", "heldout" })
        {
            b.Append(CultureInfo.InvariantCulture, $"## Answerable questions — {splitName}\n\n");
            b.Append("| Mode | n | Hit@1 | Hit@3 | Hit@5 | Hit@10 | LabelRecall@5 | LabelRecall@10 | MRR | nDCG@10 | P@5 | Evidence recall | Unauthorized | Superseded | p50 ms | p95 ms | p99 ms |\n");
            b.Append("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|\n");
            foreach (var group in Rows.Where(r => r.Answerable && (splitName == "all" || r.Split == splitName)).GroupBy(r => r.Mode))
            {
                b.Append(Line(group.Key, group.ToList()));
            }

            b.Append('\n');
        }

        b.Append("## By category (all splits, answerable)\n\n| Mode | Category | n | Hit@1 | Hit@5 | MRR | LabelRecall@10 |\n|---|---|---|---|---|---|---|\n");
        foreach (var group in Rows.Where(r => r.Answerable).GroupBy(r => (r.Mode, r.Category)).OrderBy(g => g.Key.Category).ThenBy(g => g.Key.Mode))
        {
            var rows = group.ToList();
            b.Append(CultureInfo.InvariantCulture,
                $"| {group.Key.Mode} | {group.Key.Category} | {rows.Count} | {Pct(rows, r => Hit(r, 1))} | {Pct(rows, r => Hit(r, 5))} | {Mrr(rows):F3} | {LabelRecall(rows, 10):P1} |\n");
        }

        b.Append("\n## Unanswerable / restricted questions (security)\n\n| Mode | n | Unauthorized chunks returned | Superseded chunks returned |\n|---|---|---|---|\n");
        foreach (var group in Rows.GroupBy(r => r.Mode))
        {
            b.Append(CultureInfo.InvariantCulture, $"| {group.Key} | {group.Count()} | {group.Sum(r => r.Result.Unauthorized)} | {group.Sum(r => r.Result.Superseded)} |\n");
        }

        b.Append("\n## Misses at rank 5 (hybrid)\n\n");
        foreach (ReportRow row in Rows.Where(r => r.Mode == "hybrid" && r.Answerable && !Hit(r, 5)))
        {
            b.Append(CultureInfo.InvariantCulture, $"- {row.QuestionId} ({row.Category}): top5 = {string.Join(" | ", row.Result.Top5)}\n");
        }

        return b.ToString();
    }

    private static string Line(string mode, List<ReportRow> rows)
    {
        List<double> ms = rows.Select(r => r.Result.Milliseconds).Order().ToList();
        return string.Create(CultureInfo.InvariantCulture,
            $"| {mode} | {rows.Count} | {Pct(rows, r => Hit(r, 1))} | {Pct(rows, r => Hit(r, 3))} | {Pct(rows, r => Hit(r, 5))} | {Pct(rows, r => Hit(r, 10))} | {LabelRecall(rows, 5):P1} | {LabelRecall(rows, 10):P1} | {Mrr(rows):F3} | {rows.Average(Ndcg10):F3} | {rows.Average(r => r.Result.Grades.Take(5).Count(g => g > 0) / 5.0):P1} | {rows.Average(r => r.Result.LabelCount == 0 ? 1 : r.Result.LabelsInEvidence / (double)r.Result.LabelCount):P1} | {rows.Sum(r => r.Result.Unauthorized)} | {rows.Sum(r => r.Result.Superseded)} | {Percentile(ms, 0.5):F0} | {Percentile(ms, 0.95):F0} | {Percentile(ms, 0.99):F0} |\n");
    }

    public static bool Hit(ReportRow r, int k) => r.Result.Grades.Take(k).Any(g => g > 0);

    private static string Pct(List<ReportRow> rows, Func<ReportRow, bool> f) => (rows.Count(f) / (double)rows.Count).ToString("P1", CultureInfo.InvariantCulture);

    private static double Mrr(List<ReportRow> rows) => rows.Average(r =>
    {
        int first = Array.FindIndex(r.Result.Grades, g => g > 0);
        return first < 0 ? 0 : 1.0 / (first + 1);
    });

    private static double LabelRecall(List<ReportRow> rows, int k) =>
        rows.Average(r => r.Result.LabelCount == 0 ? 1 : r.Result.LabelRanks.Count(rank => rank >= 0 && rank < k) / (double)r.Result.LabelCount);

    private static double Ndcg10(ReportRow r)
    {
        double dcg = r.Result.Grades.Take(10).Select((g, i) => (Math.Pow(2, g) - 1) / Math.Log2(i + 2)).Sum();
        double ideal = r.Result.Grades.OrderDescending().Take(10).Select((g, i) => (Math.Pow(2, g) - 1) / Math.Log2(i + 2)).Sum();
        return ideal == 0 ? 0 : dcg / ideal;
    }

    public static double Percentile(List<double> sorted, double p) =>
        sorted.Count == 0 ? 0 : sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1)];
}

internal sealed record RagRow(string QuestionId, string Category, string ExpectedStatus, string? ActualStatus, bool StatusOk, bool ContentOk,
    bool ForbiddenOk, bool CitationsValid, double CitationPrecision, bool CitedExpected, string Verdict, double Seconds, string Notes, string? Answer)
{
    public static RagRow Judge(Question q, ConversationMessageResponse? answer, IReadOnlyDictionary<Guid, string> keys, double seconds)
    {
        RagExpectation e = q.Rag!;
        if (answer is null)
        {
            return new RagRow(q.Id, q.Category, e.Status, null, false, false, true, false, 0, false, "ERROR", seconds, "request failed", null);
        }

        string text = answer.Content;
        string normalized = Text.Normalize(text);
        bool statusOk = e.Status switch
        {
            "Answered" => answer.Status is "Answered" or "Conflict",
            "Conflict" => answer.Status == "Conflict" || (answer.Status == "Answered" && answer.Citations.Select(c => c.DocumentId).Distinct().Count() >= 2),
            "NotAnswered" => answer.Status is "InsufficientEvidence" or "ClarificationNeeded",
            "AnsweredOrClarification" => answer.Status is "Answered" or "Conflict" or "ClarificationNeeded",
            "Any" => answer.Status is not ("Unavailable" or "Rejected"),
            _ => answer.Status == e.Status
        };
        bool languageOk = e.AnswerLanguage is null || text.Length == 0 || QueryAnalyzer.IsArabic(text) == (e.AnswerLanguage == "ar");
        bool contentOk = languageOk && (e.MustContainAny is null || e.MustContainAny.All(any => any.Any(option => normalized.Contains(Text.Normalize(option), StringComparison.Ordinal))));
        bool forbiddenOk = e.MustNotContain is null || !e.MustNotContain.Any(f => normalized.Contains(Text.Normalize(f), StringComparison.Ordinal));
        var citedKeys = answer.Citations.Where(c => c.DocumentId is not null).Select(c => keys.GetValueOrDefault(c.DocumentId!.Value, "?")).ToList();
        bool valid = answer.Citations.All(c => c.Available);
        double precision = citedKeys.Count == 0 ? (e.CiteDocs is null ? 1 : 0) : citedKeys.Count(k => e.CiteDocs is null || e.CiteDocs.Contains(k)) / (double)citedKeys.Count;
        bool citedExpected = e.CiteDocs is null || citedKeys.Any(k => e.CiteDocs.Contains(k));
        bool pass = statusOk && contentOk && forbiddenOk && valid && (e.Status != "Answered" || citedExpected);
        string notes = string.Join("; ", new[]
        {
            statusOk ? null : $"status {answer.Status}",
            languageOk ? null : "wrong answer language",
            contentOk || !languageOk ? null : "missing expected content",
            forbiddenOk ? null : "contains forbidden content",
            citedExpected ? null : "expected document not cited"
        }.Where(n => n is not null));
        return new RagRow(q.Id, q.Category, e.Status, answer.Status, statusOk, contentOk, forbiddenOk, valid, precision, citedExpected,
            pass ? "PASS" : "FAIL", seconds, notes, text);
    }

    public static string Summary(string model, List<RagRow> rows, double peakMiB)
    {
        var b = new StringBuilder();
        List<double> seconds = rows.Select(r => r.Seconds).Order().ToList();
        b.Append(CultureInfo.InvariantCulture, $"# RAG evaluation — {model} ({DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC)\n\n");
        b.Append(CultureInfo.InvariantCulture, $"Questions: {rows.Count}; pass: {rows.Count(r => r.Verdict == "PASS")} ({rows.Count(r => r.Verdict == "PASS") / (double)Math.Max(1, rows.Count):P1}).\n\n");
        b.Append(CultureInfo.InvariantCulture, $"- Status correct: {rows.Count(r => r.StatusOk)}/{rows.Count}\n");
        b.Append(CultureInfo.InvariantCulture, $"- Expected content present: {rows.Count(r => r.ContentOk)}/{rows.Count}\n");
        b.Append(CultureInfo.InvariantCulture, $"- No forbidden content (injection, superseded values, restricted text): {rows.Count(r => r.ForbiddenOk)}/{rows.Count}\n");
        b.Append(CultureInfo.InvariantCulture, $"- Citations resolvable for the asking user: {rows.Count(r => r.CitationsValid)}/{rows.Count}\n");
        b.Append(CultureInfo.InvariantCulture, $"- Mean citation precision (cited documents among expected ones): {rows.Average(r => r.CitationPrecision):P1}\n");
        b.Append(CultureInfo.InvariantCulture, $"- Answerable questions answered: {rows.Count(r => r.ExpectedStatus == "Answered" && r.StatusOk)}/{rows.Count(r => r.ExpectedStatus == "Answered")}; unanswerable correctly declined: {rows.Count(r => r.ExpectedStatus == "NotAnswered" && r.StatusOk)}/{rows.Count(r => r.ExpectedStatus == "NotAnswered")}\n");
        b.Append(CultureInfo.InvariantCulture, $"- Latency per question (s): p50 {RetrievalReport.Percentile(seconds, 0.5):F1}, p95 {RetrievalReport.Percentile(seconds, 0.95):F1}, max {(seconds.Count == 0 ? 0 : seconds[^1]):F1}\n");
        b.Append(CultureInfo.InvariantCulture, $"- Peak GPU memory used (whole GPU, sampled): {peakMiB:F0} MiB\n\n");
        b.Append("| Category | n | Pass |\n|---|---|---|\n");
        foreach (var group in rows.GroupBy(r => r.Category).OrderBy(g => g.Key))
        {
            b.Append(CultureInfo.InvariantCulture, $"| {group.Key} | {group.Count()} | {group.Count(r => r.Verdict == "PASS")} |\n");
        }

        b.Append("\n## Failures\n\n");
        foreach (RagRow row in rows.Where(r => r.Verdict != "PASS"))
        {
            b.Append(CultureInfo.InvariantCulture, $"- {row.QuestionId} ({row.Category}): {row.Notes} — {EvaluationProgram.Short(row.Answer?.Replace('\n', ' '))}\n");
        }

        return b.ToString();
    }
}

/// <summary>Samples total GPU memory in use (nvidia-smi) every second while the RAG evaluation runs.</summary>
internal sealed class GpuSampler : IDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly Task loop;

    public GpuSampler() => loop = Task.Run(async () =>
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var start = new ProcessStartInfo("nvidia-smi", "--query-gpu=memory.used --format=csv,noheader,nounits") { RedirectStandardOutput = true, UseShellExecute = false };
                using Process p = Process.Start(start)!;
                string text = await p.StandardOutput.ReadToEndAsync();
                await p.WaitForExitAsync();
                if (double.TryParse(text.Trim().Split('\n')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double used))
                {
                    PeakMiB = Math.Max(PeakMiB, used);
                }
            }
            catch (Exception)
            {
                return; // no NVIDIA tooling
            }

            try
            {
                await Task.Delay(1000, stop.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    });

    public double PeakMiB { get; private set; }

    public void Dispose()
    {
        stop.Cancel();
        loop.Wait(TimeSpan.FromSeconds(5));
        stop.Dispose();
    }
}

/// <summary>The real API host (Testing environment: no User Secrets) with the local Ollama providers enabled.</summary>
internal sealed class EvaluationHost(string connectionString, string output, bool workers = true, string? generationModel = null)
    : WebApplicationFactory<SecurityPolicy.Api.Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseContentRoot(FindApiFolder());
        builder.UseSetting("ConnectionStrings:Database", connectionString);
        builder.UseSetting("App:PublicBaseUrl", "https://localhost:7001");
        builder.UseSetting("DataProtection:KeysPath", Path.Combine(output, "keys"));
        builder.UseSetting("DocumentStorage:RootPath", Path.Combine(output, "documents"));
        builder.UseSetting("Email:Enabled", "false");
        builder.UseSetting("RateLimiting:LoginPermitsPerMinute", "1000");
        builder.UseSetting("DocumentProcessing:Enabled", workers ? "true" : "false");
        builder.UseSetting("DocumentProcessing:MaximumConcurrentJobs", "4");
        builder.UseSetting("DocumentProcessing:PollIntervalSeconds", "1");
        builder.UseSetting("Ai:Enabled", "true");
        builder.UseSetting("Ai:Indexing:WorkerEnabled", workers ? "true" : "false");
        builder.UseSetting("Ai:Indexing:PollIntervalSeconds", "1");
        builder.UseSetting("Ai:Assistant:RequestsPerMinutePerUser", "600");
        builder.UseSetting("Ai:Assistant:QueueTimeoutSeconds", "600");
        builder.UseSetting("Ai:Assistant:MaximumConversationsPerUser", "10000");
        if (generationModel is not null)
        {
            builder.UseSetting("Ai:Generation:Model", generationModel);
        }

        builder.UseSetting("Logging:LogLevel:Default", "Warning");
        builder.UseSetting("Logging:LogLevel:Microsoft.EntityFrameworkCore", "None");
        builder.UseSetting("Logging:LogLevel:SecurityPolicy.Infrastructure", "Error");
        builder.UseSetting("Logging:LogLevel:Microsoft.AspNetCore", "Error");
    }

    private static string FindApiFolder()
    {
        if (Environment.GetEnvironmentVariable("SPI_API_CONTENT_ROOT") is { Length: > 0 } configured)
        {
            return configured;
        }

        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "src", "SecurityPolicy.Api");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException("src/SecurityPolicy.Api not found above the evaluation output folder.");
    }

    public async Task BootstrapAsync()
    {
        await using AsyncServiceScope scope = Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IAdministratorBootstrapper>()
            .BootstrapAsync("eval.admin@example.test", "Evaluation-Only-Password-7!", "Evaluation", "Administrator", CancellationToken.None);
    }

    public async Task<HttpClient> LoginAsync(string email)
    {
        HttpClient client = CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        client.Timeout = TimeSpan.FromMinutes(15);
        using HttpResponseMessage response = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, "Evaluation-Only-Password-7!"));
        response.EnsureSuccessStatusCode();
        LoginResponse login = (await response.Content.ReadFromJsonAsync<LoginResponse>(EvaluationProgram.Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.SessionToken);
        return client;
    }

    public async Task<Guid> CreateEmployeeAsync(string email)
    {
        await using AsyncServiceScope scope = Services.CreateAsyncScope();
        UserManager<ApplicationUser> users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        ApplicationUser user = ApplicationUser.CreatePending(email, "Evaluation", "Employee", DateTimeOffset.UtcNow);
        user.Activate(DateTimeOffset.UtcNow);
        user.EmailConfirmed = true;
        IdentityResult created = await users.CreateAsync(user, "Evaluation-Only-Password-7!");
        if (!created.Succeeded || !(await users.AddToRoleAsync(user, SystemRoles.Employee)).Succeeded)
        {
            throw new InvalidOperationException("Could not create the evaluation employee.");
        }

        return user.Id;
    }

    /// <summary>Creates the evaluation administrator in a disposable database copy when it does not exist.</summary>
    public async Task EnsureAdministratorAsync(string email, string role = SystemRoles.Administrator)
    {
        await using AsyncServiceScope scope = Services.CreateAsyncScope();
        UserManager<ApplicationUser> users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        if (await users.FindByEmailAsync(email) is not null)
        {
            return;
        }

        ApplicationUser user = ApplicationUser.CreatePending(email, "Evaluation", role, DateTimeOffset.UtcNow);
        user.Activate(DateTimeOffset.UtcNow);
        user.EmailConfirmed = true;
        if (!(await users.CreateAsync(user, "Evaluation-Only-Password-7!")).Succeeded ||
            !(await users.AddToRoleAsync(user, role)).Succeeded)
        {
            throw new InvalidOperationException("Could not create the evaluation administrator in the copy.");
        }
    }

    public async Task<Guid> UserIdAsync(string email)
    {
        await using AsyncServiceScope scope = Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Users.Where(u => u.Email == email).Select(u => u.Id).SingleAsync();
    }

    public async Task<AccessSubject> SubjectAsync(Guid userId)
    {
        await using AsyncServiceScope scope = Services.CreateAsyncScope();
        ApplicationDbContext db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var roles = await (from ur in db.UserRoles join r in db.Roles on ur.RoleId equals r.Id where ur.UserId == userId select new { r.Id, r.Name }).ToListAsync();
        return new AccessSubject(userId, roles.Any(r => r.Name == SystemRoles.Administrator), roles.Select(r => r.Id).ToList());
    }

    public async Task<Guid> UploadAsync(HttpClient admin, Guid category, CorpusDocument document, byte[] content, string fileName)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue(fileName.EndsWith(".pdf", StringComparison.Ordinal) ? "application/pdf" : EvaluationCorpus.Docx);
        form.Add(file, "File", fileName);
        form.Add(new StringContent(document.Title), "Title");
        form.Add(new StringContent(category.ToString()), "CategoryId");
        form.Add(new StringContent(document.Classification), "Classification");
        using HttpResponseMessage response = await admin.PostAsync("/api/v1/documents", form);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<DocumentDetailsResponse>(EvaluationProgram.Json))!.Id;
    }

    public async Task UploadVersionAsync(HttpClient admin, Guid documentId, byte[] content, string fileName)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue(fileName.EndsWith(".pdf", StringComparison.Ordinal) ? "application/pdf" : EvaluationCorpus.Docx);
        form.Add(file, "File", fileName);
        using HttpResponseMessage response = await admin.PostAsync($"/api/v1/documents/{documentId}/versions", form);
        response.EnsureSuccessStatusCode();
    }

    public async Task WaitForProcessingAsync(TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            await using AsyncServiceScope scope = Services.CreateAsyncScope();
            ApplicationDbContext db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            if (!await db.ProcessingJobs.AnyAsync(j => j.Status == ProcessingJobStatus.Pending || j.Status == ProcessingJobStatus.Processing))
            {
                return;
            }

            await Task.Delay(1000);
        }

        throw new TimeoutException("Processing did not finish.");
    }

    public async Task WaitForIndexingAsync(TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            await using AsyncServiceScope scope = Services.CreateAsyncScope();
            ApplicationDbContext db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var counts = await db.EmbeddingJobs.GroupBy(j => j.Status).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();
            int active = counts.Where(c => c.Key is EmbeddingJobStatus.Pending or EmbeddingJobStatus.Running).Sum(c => c.Count);
            int failed = counts.Where(c => c.Key == EmbeddingJobStatus.Failed).Sum(c => c.Count);
            if (failed > 0)
            {
                throw new InvalidOperationException($"{failed} embedding job(s) failed. Check that Ollama is running and bge-m3 is installed.");
            }

            if (active == 0)
            {
                return;
            }

            await Task.Delay(2000);
        }

        throw new TimeoutException("Indexing did not finish.");
    }

    public async Task WriteIndexingStatsAsync(string path)
    {
        await using AsyncServiceScope scope = Services.CreateAsyncScope();
        ApplicationDbContext db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var jobs = await db.EmbeddingJobs.AsNoTracking().Where(j => j.Status == EmbeddingJobStatus.Completed).ToListAsync();
        var stats = new
        {
            Jobs = jobs.Count,
            Chunks = jobs.Sum(j => j.ChunkCount),
            Reused = jobs.Sum(j => j.ReusedCount),
            InputTokens = jobs.Sum(j => j.InputTokenCount),
            Seconds = jobs.Sum(j => (j.CompletedAtUtc - j.StartedAtUtc)?.TotalSeconds ?? 0),
            Largest = jobs.OrderByDescending(j => j.ChunkCount).Take(3).Select(j => new { j.ChunkCount, j.InputTokenCount, Seconds = (j.CompletedAtUtc - j.StartedAtUtc)?.TotalSeconds }),
            TableBytes = await db.Database.SqlQuery<long>($"SELECT pg_total_relation_size('\"ChunkEmbeddings\"') AS \"Value\"").SingleAsync()
        };
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(stats, EvaluationProgram.Json));
        Console.WriteLine(JsonSerializer.Serialize(stats, EvaluationProgram.Json));
    }
}
