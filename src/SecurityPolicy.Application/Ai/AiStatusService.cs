using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Audit;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Application.Documents;
using SecurityPolicy.Application.Retrieval;
using SecurityPolicy.Contracts.Ai;
using SecurityPolicy.Domain.Audit;

namespace SecurityPolicy.Application.Ai;

public interface IAiStatusService
{
    /// <summary>Safe availability for any signed-in user (no model names or endpoints).</summary>
    Task<AiAvailabilityResponse> GetAvailabilityAsync(CancellationToken cancellationToken);

    Task<Result<AiStatusResponse>> GetStatusAsync(CancellationToken cancellationToken);

    Task<Result<RetrievalDiagnosticsResponse>> DiagnoseAsync(RetrievalDiagnosticsRequest request, CancellationToken cancellationToken);
}

internal sealed class AiStatusService(
    IAccessSubjectResolver subjects,
    IAiHealthProbe probe,
    IEmbeddingProvider embeddings,
    IChatCompletionProvider generator,
    IRetrievalService retrieval,
    IRetrievalScopeResolver scopes,
    Assistant.IQueryUnderstandingService understanding,
    Assistant.GenerationGate gate,
    IAuditService audit,
    IOptions<AiOptions> options,
    TimeProvider clock) : IAiStatusService
{
    public async Task<AiAvailabilityResponse> GetAvailabilityAsync(CancellationToken cancellationToken)
    {
        AiOptions o = options.Value;
        bool test = embeddings.Model.IsTestProvider || generator.Model.IsTestProvider;
        if (!o.Enabled)
        {
            return new AiAvailabilityResponse(false, false, "Disabled", "The AI assistant is not enabled on this system.", test);
        }

        AiProviderHealth generation = await probe.CheckGenerationAsync(cancellationToken);
        AiProviderHealth embedding = await probe.CheckEmbeddingAsync(cancellationToken);
        bool ready = generation.Reachable && generation.ModelInstalled && embedding.Reachable && embedding.ModelInstalled;
        return ready
            ? new AiAvailabilityResponse(true, true, "Available", test
                ? "Test mode: answers come from a deterministic test provider, not a real AI model."
                : "Answers are generated on this organization's own servers from documents you are allowed to read.", test)
            : new AiAvailabilityResponse(true, false, "Unavailable", "The AI assistant is temporarily unavailable. Try again later.", test);
    }

    public async Task<Result<AiStatusResponse>> GetStatusAsync(CancellationToken cancellationToken)
    {
        if (!(await subjects.ResolveAsync(cancellationToken)).IsAdministrator)
        {
            return Errors.Forbidden();
        }

        AiOptions o = options.Value;
        AiProviderHealth embedding = o.Enabled ? await probe.CheckEmbeddingAsync(cancellationToken) : new AiProviderHealth(false, false, "AI is disabled.");
        AiProviderHealth generation = o.Enabled ? await probe.CheckGenerationAsync(cancellationToken) : new AiProviderHealth(false, false, "AI is disabled.");
        bool local = AiOptionsValidator.IsLoopback(new Uri(o.Ollama.BaseUrl));
        return new AiStatusResponse(o.Enabled,
            Provider("Embedding", embeddings.Model.Provider, embeddings.Model.Model, embedding, local, embeddings.Model.IsTestProvider),
            Provider("Generation", generator.Model.Provider, generator.Model.Model, generation, local, generator.Model.IsTestProvider),
            embeddings.Model.Space, embeddings.Model.Dimensions, embeddings.Model.MaximumInputTokens, generator.Model.ContextTokens,
            o.Indexing.WorkerEnabled, o.Indexing.AutoIndexPublishedResults, clock.GetUtcNow());
    }

    private static AiProviderStatusResponse Provider(string role, string provider, string model, AiProviderHealth health, bool local, bool test)
    {
        string state = health.Reachable && health.ModelInstalled ? "Ready" : health.Reachable ? "ModelMissing" : "Unreachable";
        return test
            ? new AiProviderStatusResponse(role, provider, model, true, true, "Test", "Deterministic test provider (automated tests only; not real AI).", true, true)
            : new AiProviderStatusResponse(role, provider, model, health.Reachable, health.ModelInstalled, state, health.Message, local, false);
    }

    public async Task<Result<RetrievalDiagnosticsResponse>> DiagnoseAsync(RetrievalDiagnosticsRequest request, CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        if (!subject.IsAdministrator)
        {
            return Errors.Forbidden();
        }

        string question = (request.Question ?? string.Empty).Trim();
        if (question.Length is 0 or > 1000)
        {
            return Errors.Validation("Enter a question of at most 1,000 characters.", nameof(request.Question));
        }

        // Runs as the administrator (whose access already covers every active document); it never impersonates others.
        QueryInterpretationResponse? interpretation = null;
        var retrievalRequest = new RetrievalRequest(question);
        if (request.UseQueryUnderstanding)
        {
            // The same interpretation step the assistant runs (single message, no conversation), on the shared GPU slot.
            RetrievalScope scope = await scopes.ResolveAsync(subject, cancellationToken);
            using IDisposable? slot = await gate.EnterAsync(cancellationToken);
            if (slot is not null)
            {
                try
                {
                    Assistant.QueryUnderstandingResult understood = await understanding.UnderstandAsync(question, [], scope, cancellationToken);
                    Assistant.QueryPlan plan = understood.Plan;
                    retrievalRequest = new RetrievalRequest(plan.StandaloneQuestion)
                    {
                        AdditionalQueries = plan.SearchQueries,
                        FocusDocumentIds = plan.FocusDocumentIds,
                        AsksForMetadata = plan.AsksForMetadata,
                        Diverse = plan.IsBroad && plan.FocusDocumentIds.Count == 0
                    };
                    interpretation = new QueryInterpretationResponse(plan.Intent.ToString(), plan.Task.ToString(), plan.StandaloneQuestion, plan.SearchQueries,
                        scope.Entries.Where(e => plan.FocusDocumentIds.Contains(e.DocumentId)).Select(e => e.Title).ToList(), plan.AnswerLanguage, plan.IsBroad,
                        plan.AsksForMetadata, plan.UsedModel, Math.Round(understood.Milliseconds, 1));
                }
                catch (AiProviderException)
                {
                    interpretation = null; // diagnostics still run with the question as typed
                }
            }
        }

        RetrievalOutcome outcome = await retrieval.RetrieveAsync(retrievalRequest, subject, RetrievalMode.Hybrid, cancellationToken);
        await audit.RecordAsync(AuditActions.RetrievalDiagnosticsRun, AuditOutcome.Success, "Retrieval", null, new Dictionary<string, string?>
        {
            ["candidates"] = outcome.Candidates.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["evidence"] = outcome.Evidence.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }, cancellationToken: cancellationToken);
        HashSet<Guid> neighbours = outcome.Evidence.Where(e => e.IsNeighbour).Select(e => e.Chunk.Id).ToHashSet();
        return new RetrievalDiagnosticsResponse(question, outcome.Analysis.Identifiers.Select(i => $"{i.Display} ({i.Kind})").ToList(),
            outcome.Analysis.Language, outcome.EmbeddingSpace, outcome.SemanticUsed, outcome.SemanticStrategy.ToString(), outcome.SemanticUnavailableReason,
            outcome.Scope.Entries.Count, outcome.Scope.ChunkCount, outcome.EmbeddedAuthorizedChunks,
            Math.Round(outcome.Timings.Embedding, 1), Math.Round(outcome.Timings.Semantic, 1), Math.Round(outcome.Timings.Lexical, 1),
            Math.Round(outcome.Timings.Identifier, 1), Math.Round(outcome.Timings.Total, 1), options.Value.Retrieval.ContextTokenBudget,
            outcome.Evidence.Sum(e => e.EstimatedTokens),
            outcome.Candidates.Take(40).Select(c => new RetrievalCandidateResponse(c.FinalRank, c.Chunk.Id, c.Scope.DocumentId, c.Scope.Title,
                c.Scope.VersionNumber, c.Chunk.ChunkIndex, c.Chunk.SourceReference, c.Chunk.SectionPath,
                c.Chunk.Text.Length <= 400 ? c.Chunk.Text : c.Chunk.Text[..400] + "…",
                c.SemanticRank, c.SemanticSimilarity is { } s ? Math.Round(s, 4) : null, c.LexicalRank,
                c.LexicalScore is { } l ? Math.Round(l, 4) : null, c.IdentifierRank, c.IdentifierMatch, Math.Round(c.FusedScore, 5),
                c.NoiseMultiplier, c.NoiseReason, c.Selected, c.SelectionReason)).ToList()
            .Concat(outcome.Evidence.Where(e => e.IsNeighbour).Select(e => new RetrievalCandidateResponse(0, e.Chunk.Id, e.Scope.DocumentId, e.Scope.Title,
                e.Scope.VersionNumber, e.Chunk.ChunkIndex, e.Chunk.SourceReference, e.Chunk.SectionPath,
                e.Chunk.Text.Length <= 400 ? e.Chunk.Text : e.Chunk.Text[..400] + "…", null, null, null, null, null, null, 0, 1, null, true,
                "Neighbouring chunk added to keep the section together")))
            .Where(c => c.FinalRank > 0 || neighbours.Contains(c.ChunkId)).ToList(), interpretation,
            outcome.Scope.Entries.Where(e => outcome.FocusDocuments.Contains(e.DocumentId)).Select(e => e.Title).ToList());
    }
}
