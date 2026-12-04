using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using SecurityPolicy.Application.Processing;
using SecurityPolicy.Application.Users;
using SecurityPolicy.Contracts.Auth;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Domain.Processing;
using SecurityPolicy.Infrastructure.Persistence;
using SecurityPolicy.Infrastructure.Processing;
using SecurityPolicy.Tests.Shared;

namespace SecurityPolicy.Benchmarks;

/// <summary>
/// Repeatable document-processing benchmark. Stage A runs extraction, normalization and chunking in-process for every
/// corpus document (no database). Stage B runs the real pipeline — HTTP upload, durable job, background worker,
/// PostgreSQL publication — on a disposable PostgreSQL container with temporary storage, for several batch sizes and
/// worker concurrencies, then verifies stored results, deterministic reprocessing and worker recovery. Every number in
/// the report is measured in the run that writes it; the environment is recorded with it.
/// </summary>
public static class BenchmarkProgram
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string Password = "Benchmark-Only-Passw0rd!";

    public static async Task<int> Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        // Outside a test project WebApplicationFactory cannot infer the API's content root; point it at src/SecurityPolicy.Api.
        string? root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "src", "SecurityPolicy.Api", "SecurityPolicy.Api.csproj")))
        {
            root = Path.GetDirectoryName(root.TrimEnd(Path.DirectorySeparatorChar));
        }

        System.Environment.SetEnvironmentVariable("ASPNETCORE_TEST_CONTENTROOT_SECURITYPOLICY_API",
            Path.Combine(root ?? throw new InvalidOperationException("Run the benchmark from the repository."), "src", "SecurityPolicy.Api"));
        if (Argument(args, "--ocr-eval") is { } ocrFolder)
        {
            return OcrEvaluation.Run(ocrFolder, Argument(args, "--reference")!, Argument(args, "--worker")!,
                Argument(args, "--out") ?? Path.Combine(Path.GetTempPath(), "spi-ocr-eval.md"));
        }

        if (Argument(args, "--profile") is { } profileFolder)
        {
            return Profile(profileFolder, Argument(args, "--out") ?? Path.Combine(Path.GetTempPath(), "spi-profile.csv"));
        }

        bool quick = args.Contains("--quick");
        string output = Argument(args, "--out") ?? Path.Combine(Path.GetTempPath(), "spi-benchmark", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        string? publicFolder = Argument(args, "--public");
        Directory.CreateDirectory(output);
        var report = new Report(output);
        report.Line($"# Document-processing benchmark — {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC");
        report.Line();
        report.Environment(quick, publicFolder);

        List<CorpusItem> corpus = Corpus.Build(quick, publicFolder);
        report.Corpus(corpus);

        StageA(corpus, quick, report);
        await StageB(corpus, quick, report);
        report.Save();
        Console.WriteLine($"Report: {Path.Combine(output, "benchmark.md")}");
        return 0;
    }

    /// <summary>
    /// Size profile of real documents (no database): runs the application's extractor, assembler and chunker on every
    /// PDF in a folder with measurement limits far above the configured ones, and reports the true page, block,
    /// character and chunk counts against the configured limits, plus time, allocations and a right-to-left check
    /// (frequent Arabic words found in reading order versus reversed).
    /// </summary>
    private static int Profile(string folder, string output)
    {
        var configured = new DocumentProcessingOptions();
        var measuring = new ExtractionLimits(10_000, 200_000, 20_000_000, 10_000, 1024L * 1024 * 1024);
        string[] arabicWords = ["السيبراني", "الأمن", "ضوابط", "المعلومات", "الأمني"];
        var csv = new StringBuilder("file,bytes,pages,rawBlocks,blocks,characters,chunks,extractMs,totalMs,allocatedMiB,arabicForward,arabicReversed,exceedsConfigured\n");
        foreach (string file in Directory.GetFiles(folder, "*.pdf").Order())
        {
            byte[] content = File.ReadAllBytes(file);
            GC.Collect();
            long allocatedBefore = GC.GetTotalAllocatedBytes(true);
            var watch = Stopwatch.StartNew();
            string line;
            try
            {
                RawExtraction raw = new PdfTextExtractor().Extract(content, measuring, CancellationToken.None);
                double extractMs = watch.Elapsed.TotalMilliseconds;
                NormalizedContent normalized = ContentAssembler.Assemble(raw.Blocks, measuring);
                IReadOnlyList<ChunkDraft> chunks = DocumentChunker.Chunk(normalized, configured.Chunking);
                double totalMs = watch.Elapsed.TotalMilliseconds;
                if (Environment.GetEnvironmentVariable("SPI_PROFILE_HASHES") is { Length: > 0 } hashFolder)
                {
                    // Per-chunk SHA-256 list, comparable with DocumentChunks.ContentHash (equivalence checks of stored results).
                    File.WriteAllLines(Path.Combine(hashFolder, Path.GetFileNameWithoutExtension(file) + ".hashes"), chunks.Select(c => c.ContentHash.ToLowerInvariant()));
                    File.WriteAllText(Path.Combine(hashFolder, Path.GetFileNameWithoutExtension(file) + ".text.txt"), normalized.Text);
                    File.WriteAllText(Path.Combine(hashFolder, Path.GetFileNameWithoutExtension(file) + ".ocr"),
                        $"{raw.PageCount},{raw.PagesWithoutText.Count},{TextCoverage.Classify(raw.PageCount, raw.PagesWithoutText.Count)},{string.Join(' ', raw.PagesWithoutText)}");
                    File.WriteAllText(Path.Combine(hashFolder, Path.GetFileNameWithoutExtension(file) + ".chunks.txt"),
                        string.Join("\n", chunks.Select(c => $"===== {c.ChunkIndex} p{c.StartPage}-{c.EndPage} {c.SectionHeading}\n{c.Text}")));
                }

                double allocated = (GC.GetTotalAllocatedBytes(true) - allocatedBefore) / 1024.0 / 1024.0;
                if (Environment.GetEnvironmentVariable("SPI_PROFILE_PAGES") is { Length: > 0 } pagesFile)
                {
                    // Per page: body characters kept after page-furniture removal, images and image coverage of the page.
                    using var pdf = UglyToad.PdfPig.PdfDocument.Open(content, new UglyToad.PdfPig.ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true });
                    var body = raw.Blocks.Where(b => b.PageNumber is not null).GroupBy(b => b.PageNumber!.Value).ToDictionary(g => g.Key, g => g.Sum(b => b.Text.Length));
                    var rows = new StringBuilder();
                    for (int p = 1; p <= pdf.NumberOfPages; p++)
                    {
                        var page = pdf.GetPage(p);
                        var images = page.GetImages().ToList();
                        double area = Math.Max(1, page.Width * page.Height);
                        double covered = Math.Min(1, images.Sum(i => Math.Max(0, i.BoundingBox.Width) * Math.Max(0, i.BoundingBox.Height)) / area);
                        rows.Append(CultureInfo.InvariantCulture, $"{Path.GetFileNameWithoutExtension(file)},{p},{body.GetValueOrDefault(p)},{page.Letters.Count},{images.Count},{covered:F2}\n");
                    }

                    File.AppendAllText(pagesFile, rows.ToString());
                }

                int forward = arabicWords.Sum(w => Count(normalized.Text, w));
                int reversed = arabicWords.Sum(w => Count(normalized.Text, new string(w.Reverse().ToArray())));
                var exceeded = new List<string>();
                if (raw.PageCount > configured.MaximumPdfPages) { exceeded.Add("pages"); }
                if (raw.Blocks.Count > configured.MaximumContentBlocks || normalized.Blocks.Count > configured.MaximumContentBlocks) { exceeded.Add("blocks"); }
                if (normalized.Text.Length > configured.MaximumExtractedCharacters) { exceeded.Add("characters"); }
                if (extractMs > configured.ExtractionTimeoutSeconds * 1000.0) { exceeded.Add("timeout"); }
                line = string.Join(',', Path.GetFileName(file), content.Length, raw.PageCount, raw.Blocks.Count, normalized.Blocks.Count, normalized.Text.Length,
                    chunks.Count, extractMs.ToString("F0", CultureInfo.InvariantCulture), totalMs.ToString("F0", CultureInfo.InvariantCulture),
                    allocated.ToString("F0", CultureInfo.InvariantCulture), forward, reversed, string.Join('+', exceeded), PdfLetters(content), normalized.Text.EnumerateRunes().Count(r => r.Value > 0xFFFF),
                    Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', chunks.Select(c => c.Text))))));
            }
            catch (DocumentExtractionException exception)
            {
                line = string.Join(',', Path.GetFileName(file), content.Length, "", "", "", "", "", "", "", "", "", "", exception.Code.ToString());
            }

            csv.AppendLine(line);
            Console.WriteLine(line);
        }

        Console.WriteLine($"Peak working set of the profiling process: {Process.GetCurrentProcess().PeakWorkingSet64 / 1024.0 / 1024:F0} MiB");
        File.WriteAllText(output, csv.ToString());
        Console.WriteLine($"Profile: {output}");
        return 0;

        static int PdfLetters(byte[] pdf)
        {
            using var document = UglyToad.PdfPig.PdfDocument.Open(pdf, new UglyToad.PdfPig.ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true });
            var pages = document.GetPages().ToList();
            Console.Error.WriteLine($"  images={pages.Sum(p => p.GetImages().Count())} pathOps={pages.Sum(p => p.Paths.Count)} lettersOnPage5={(pages.Count > 4 ? pages[4].Letters.Count : 0)}");
            return pages.Sum(p => p.Letters.Count(l => !string.IsNullOrWhiteSpace(l.Value)));
        }

        static int Count(string text, string word)
        {
            int count = 0;
            for (int i = text.IndexOf(word, StringComparison.Ordinal); i >= 0; i = text.IndexOf(word, i + word.Length, StringComparison.Ordinal))
            {
                count++;
            }

            return count;
        }
    }

    private static string? Argument(string[] args, string name)
    {
        int index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    // ------------------------------------------------------------------ stage A

    private static void StageA(List<CorpusItem> corpus, bool quick, Report report)
    {
        var options = new DocumentProcessingOptions();
        ExtractionLimits limits = options.ExtractionLimits;
        int runs = quick ? 1 : 3;
        report.Line("## Stage A — in-process pipeline (no database)");
        report.Line();
        report.Line($"Extraction, normalization and chunking with the production limits and chunk options " +
            $"({options.ChunkTargetTokens}/{options.ChunkMaximumTokens}/{options.ChunkOverlapTokens}/{options.ChunkMinimumTokens}); " +
            $"median of {runs} run(s) per document; allocations are total managed bytes allocated during one run.");
        report.Line();
        report.Line("| Document | Size | Pages | Outcome | Extract ms | Assemble ms | Chunk ms | Allocated MiB | Blocks | Chunks | Tokens p50 / p90 / max | < min | Deterministic | Sentence recall | Citation accuracy | Invariant violations | Uncovered chars |");
        report.Line("| --- | ---: | ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: | --- | ---: | --- | ---: | ---: | ---: | ---: |");
        foreach (CorpusItem item in corpus)
        {
            IDocumentTextExtractor extractor = item.ContentType == EnterpriseFixtures.PdfType ? new PdfTextExtractor() : new DocxTextExtractor();
            var timings = new List<(double Extract, double Assemble, double Chunk, long Allocated)>();
            List<string>? firstHashes = null;
            bool deterministic = true;
            RawExtraction? raw = null;
            NormalizedContent? content = null;
            IReadOnlyList<ChunkDraft>? chunks = null;
            string outcome = "Completed";
            for (int run = 0; run < runs; run++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                long before = GC.GetTotalAllocatedBytes(true);
                var watch = Stopwatch.StartNew();
                try
                {
                    raw = extractor.Extract(item.Content, limits, CancellationToken.None);
                }
                catch (DocumentExtractionException exception)
                {
                    outcome = exception.Code.ToString();
                    break;
                }

                double extract = watch.Elapsed.TotalMilliseconds;
                content = ContentAssembler.Assemble(raw.Blocks, limits);
                double assemble = watch.Elapsed.TotalMilliseconds - extract;
                if (content.Blocks.Count == 0)
                {
                    outcome = raw.PageCount is not null ? "RequiresOcr" : "NoExtractableText";
                    break;
                }

                chunks = DocumentChunker.Chunk(content, options.Chunking);
                double chunk = watch.Elapsed.TotalMilliseconds - extract - assemble;
                timings.Add((extract, assemble, chunk, GC.GetTotalAllocatedBytes(true) - before));
                List<string> hashes = [.. chunks.Select(c => c.ContentHash)];
                firstHashes ??= hashes;
                deterministic &= firstHashes.SequenceEqual(hashes);
            }

            if (timings.Count == 0 || content is null || chunks is null || raw is null)
            {
                report.Line($"| {item.Name} | {Size(item.Content.Length)} | — | {outcome} | — | — | — | — | — | — | — | — | — | — | — | — | — |");
                report.StageA.Add(new { item.Name, item.Group, outcome });
                continue;
            }

            int[] tokens = [.. chunks.Select(c => c.EstimatedTokenCount).Order()];
            EvaluationResult? evaluation = item.Truth is null ? null : CorpusEvaluator.Evaluate(content, chunks, options.Chunking, item.Truth);
            EvaluationResult structural = evaluation ?? CorpusEvaluator.Evaluate(content, chunks, options.Chunking, []);
            double Median(Func<(double Extract, double Assemble, double Chunk, long Allocated), double> f) =>
                timings.Select(f).Order().ElementAt(timings.Count / 2);
            report.Line(string.Create(CultureInfo.InvariantCulture,
                $"| {item.Name} | {Size(item.Content.Length)} | {raw.PageCount?.ToString(CultureInfo.InvariantCulture) ?? "—"} | {outcome} | {Median(t => t.Extract):0} | {Median(t => t.Assemble):0} | {Median(t => t.Chunk):0} | {Median(t => t.Allocated) / 1048576:0} | {content.Blocks.Count:N0} | {chunks.Count:N0} | {Percentile(tokens, 50)} / {Percentile(tokens, 90)} / {tokens[^1]} | {tokens.Count(t => t < options.ChunkMinimumTokens)} | {(runs > 1 ? (deterministic ? "yes" : "**NO**") : "1 run")} | {(evaluation is null ? "n/a (no ground truth)" : $"{evaluation.Found}/{evaluation.Sentences}")} | {(evaluation is null ? "n/a" : $"{evaluation.CitationAccuracy:P1}")} | {structural.ChunkInvariantViolations} | {structural.UncoveredCharacters} |"));
            report.StageA.Add(new
            {
                item.Name,
                item.Group,
                outcome,
                Bytes = item.Content.Length,
                raw.PageCount,
                ExtractMs = Median(t => t.Extract),
                AssembleMs = Median(t => t.Assemble),
                ChunkMs = Median(t => t.Chunk),
                AllocatedBytes = Median(t => t.Allocated),
                Blocks = content.Blocks.Count,
                Chunks = chunks.Count,
                TokensP50 = Percentile(tokens, 50),
                TokensP90 = Percentile(tokens, 90),
                TokensMax = tokens[^1],
                Deterministic = deterministic,
                evaluation?.Found,
                evaluation?.Sentences,
                evaluation?.CitedCorrectly,
                structural.ChunkInvariantViolations,
                structural.UncoveredCharacters,
                TocChunks = chunks.Count(c => StructureRules.TableOfContentsShare(c.Text) > 0.5)
            });
        }

        report.Line();
    }

    // ------------------------------------------------------------------ stage B

    private sealed record Uploaded(Guid VersionId, CorpusItem Item);

    private static async Task StageB(List<CorpusItem> corpus, bool quick, Report report)
    {
        report.Line("## Stage B — end-to-end (API upload → durable job → worker → PostgreSQL)");
        report.Line();
        await using var postgres = await DisposablePostgres.StartAsync();
        string scratch = Path.Combine(Path.GetTempPath(), "spi-benchmark-host", Guid.NewGuid().ToString("N"));
        report.Line($"Disposable PostgreSQL container `{postgres.Name}` ({postgres.ServerVersion}); temporary storage under the system temp folder; " +
            "the API runs in-process (WebApplicationFactory, environment `Testing`, no User Secrets) with email disabled.");
        report.Line();
        try
        {
            // Migrate and bootstrap with the worker off (it would otherwise poll a database without tables), then start it.
            await using (var setup = new BenchmarkHost(postgres.ConnectionString, scratch, concurrency: 2, workerEnabled: false))
            {
                await setup.MigrateAsync();
                await setup.BootstrapAsync();
            }

            BenchmarkHost host = new(postgres.ConnectionString, scratch, concurrency: 2, workerEnabled: true);
            HttpClient client = await host.ClientAsync();
            Guid category = await CreateCategoryAsync(client);
            Dictionary<string, long> sizesBefore = await TableSizesAsync(postgres.ConnectionString);

            List<CorpusItem> mixed = [.. corpus.Where(c => c.Group is "small" or "medium" or "failure")];
            int[] batches = quick ? [1, 10] : [1, 10, 50, 100];
            report.Line("### Throughput by batch size (MaximumConcurrentJobs = 2)");
            report.Line();
            report.Line("Documents cycle through the small, medium and failure groups. Time runs from the first upload request until every job is terminal. Memory is the benchmark process (API host, worker, HTTP client and EF Core in one process), sampled every 100 ms.");
            report.Line();
            report.Line(BatchHeader);
            report.Line(BatchSeparator);
            var all = new List<Uploaded>();
            foreach (int size in batches)
            {
                List<CorpusItem> items = [.. Enumerable.Range(0, size).Select(i => mixed[(i + all.Count) % mixed.Count])];
                BatchResult result = await RunBatchAsync(host, client, category, items, $"{size} documents, concurrency 2");
                all.AddRange(result.Uploaded);
                report.Line(result.Row);
                report.StageB.Add(result.Data);
            }

            if (!quick)
            {
                // CPU-bound comparison: 12 copies of the 57-page control catalogue at worker concurrency 1, 2 and 4.
                CorpusItem heavy = corpus.Single(c => c.Name == "control-catalog-large");
                foreach (int concurrency in new[] { 1, 2, 4 })
                {
                    await host.DisposeAsync();
                    host = new BenchmarkHost(postgres.ConnectionString, scratch, concurrency, workerEnabled: true);
                    client = await host.ClientAsync();
                    List<CorpusItem> items = [.. Enumerable.Repeat(heavy, 12)];
                    BatchResult result = await RunBatchAsync(host, client, category, items, $"12 x 57-page catalogue, concurrency {concurrency}");
                    all.AddRange(result.Uploaded);
                    report.Line(result.Row);
                    report.StageB.Add(result.Data);
                }

                await host.DisposeAsync();
                host = new BenchmarkHost(postgres.ConnectionString, scratch, concurrency: 2, workerEnabled: true);
                client = await host.ClientAsync();
            }

            List<CorpusItem> large = [.. corpus.Where(c => c.Group is "large" or "public")];
            if (large.Count > 0)
            {
                BatchResult result = await RunBatchAsync(host, client, category, large, $"large and public documents ({large.Count}), concurrency 2");
                all.AddRange(result.Uploaded);
                report.Line(result.Row);
                report.StageB.Add(result.Data);
            }

            report.Line();
            await ReportJobsAsync(host, all, report);
            Dictionary<string, long> sizesAfter = await TableSizesAsync(postgres.ConnectionString);
            await ReportStorageAsync(host, sizesBefore, sizesAfter, report);
            await VerifyStoredAsync(host, all, report);
            await DeterminismAsync(host, client, all, quick ? 3 : 8, report);
            await host.DisposeAsync();
            await RecoveryAsync(postgres.ConnectionString, scratch, category, [.. corpus.Where(c => c.Group == "medium")], report);
            report.Line("### Host log health");
            report.Line();
            report.Line($"Error or critical log entries written by the API host during Stage B: {LogCounter.Errors} (warnings: {LogCounter.Warnings}; expected warnings are the intentional failures and the simulated crash recovery; an error from EF Core reading `__EFMigrationsHistory` is its normal probe while migrating the empty database). Messages:");
            report.Line();
            foreach (string message in LogCounter.Messages)
            {
                report.Line($"- `{message.Replace('`', '\x27')}`");
            }

            report.Line();
            report.StageB.Add(new { LogCounter.Errors, LogCounter.Warnings, LogCounter.Messages });
        }
        finally
        {
            try
            {
                Directory.Delete(scratch, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private const string BatchHeader = "| Run | Documents | Wall time s | Documents / min | Completed | Failed (expected) | Requires OCR | Other | Job duration p50 / p95 / max s | Peak working set MiB | Peak managed heap MiB |";
    private const string BatchSeparator = "| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- | ---: | ---: |";

    private sealed record BatchResult(List<Uploaded> Uploaded, string Row, object Data);

    private static async Task<BatchResult> RunBatchAsync(BenchmarkHost host, HttpClient client, Guid category, List<CorpusItem> items, string label)
    {
        using var sampler = new MemorySampler();
        var watch = Stopwatch.StartNew();
        var uploaded = new List<Uploaded>();
        foreach (CorpusItem item in items)
        {
            uploaded.Add(new Uploaded(await UploadAsync(client, category, item), item));
        }

        List<DocumentProcessingJob> jobs = await WaitForTerminalAsync(host, [.. uploaded.Select(u => u.VersionId)], TimeSpan.FromMinutes(30));
        double wall = watch.Elapsed.TotalSeconds;
        sampler.Stop();
        double[] durations = [.. jobs.Where(j => j.StartedAtUtc is not null && j.CompletedAtUtc is not null)
            .Select(j => (j.CompletedAtUtc!.Value - j.StartedAtUtc!.Value).TotalSeconds).Order()];
        int completed = jobs.Count(j => j.Status == ProcessingJobStatus.Completed);
        int failed = jobs.Count(j => j.Status == ProcessingJobStatus.Failed);
        int ocr = jobs.Count(j => j.Status == ProcessingJobStatus.RequiresOcr);
        int expectedFailures = uploaded.Count(u => u.Item.ExpectedFailure is not null && u.Item.ExpectedFailure != "RequiresOcr");
        int other = jobs.Count - completed - failed - ocr;
        string row = string.Create(CultureInfo.InvariantCulture,
            $"| {label} | {items.Count} | {wall:0.0} | {items.Count / wall * 60:0.0} | {completed} | {failed} ({expectedFailures}) | {ocr} | {other} | {Percentile(durations, 50):0.00} / {Percentile(durations, 95):0.00} / {(durations.Length == 0 ? 0 : durations[^1]):0.00} | {sampler.PeakWorkingSet / 1048576:0} | {sampler.PeakHeap / 1048576:0} |");
        return new BatchResult(uploaded, row, new
        {
            label,
            Documents = items.Count,
            WallSeconds = wall,
            PerMinute = items.Count / wall * 60,
            completed,
            failed,
            expectedFailures,
            ocr,
            other,
            DurationP50 = Percentile(durations, 50),
            DurationP95 = Percentile(durations, 95),
            PeakWorkingSet = sampler.PeakWorkingSet,
            PeakHeap = sampler.PeakHeap
        });
    }

    private static async Task ReportJobsAsync(BenchmarkHost host, List<Uploaded> all, Report report)
    {
        var ids = all.Select(u => u.VersionId).ToHashSet();
        var results = await host.WithDbAsync(db => db.ProcessingResults.AsNoTracking().Where(r => r.IsActive).ToListAsync());
        results = [.. results.Where(r => ids.Contains(r.DocumentVersionId))];
        var unexpected = new List<string>();
        foreach (Uploaded upload in all)
        {
            DocumentProcessingJob job = await host.WithDbAsync(db => db.ProcessingJobs.AsNoTracking().Where(j => j.DocumentVersionId == upload.VersionId)
                .OrderByDescending(j => j.Generation).FirstAsync());
            string expected = upload.Item.ExpectedFailure ?? "Completed";
            string actual = job.Status == ProcessingJobStatus.Failed ? job.FailureCode.ToString()! : job.Status.ToString();
            if (expected != actual)
            {
                unexpected.Add($"{upload.Item.Name}: expected {expected}, got {actual}");
            }
        }

        report.Line("### Outcomes");
        report.Line();
        report.Line(string.Concat(
            $"{all.Count} uploads; {results.Count} published results with {results.Sum(r => r.ChunkCount):N0} chunks and {results.Sum(r => r.ContentBlockCount):N0} blocks. " +
            $"Unexpected outcomes: {(unexpected.Count == 0 ? "none" : string.Join("; ", unexpected.Distinct()))}. " +
            "Expected failures are the encrypted PDF (PasswordProtected) and the damaged PDF (InvalidDocument); the image-only PDF is expected to require OCR."));
        report.Line();
        report.StageB.Add(new { Uploads = all.Count, Results = results.Count, Chunks = results.Sum(r => r.ChunkCount), Unexpected = unexpected });
    }

    private static async Task ReportStorageAsync(BenchmarkHost host, Dictionary<string, long> before, Dictionary<string, long> after, Report report)
    {
        long chunks = await host.WithDbAsync(db => db.DocumentChunks.LongCountAsync());
        long blocks = await host.WithDbAsync(db => db.ContentBlocks.LongCountAsync());
        long characters = await host.WithDbAsync(db => db.ProcessingResults.SumAsync(r => (long)r.CharacterCount));
        report.Line("### Database storage growth (pg_total_relation_size, including indexes and TOAST)");
        report.Line();
        report.Line("| Table | Before | After | Growth |");
        report.Line("| --- | ---: | ---: | ---: |");
        foreach (string table in new[] { "DocumentProcessingJobs", "DocumentProcessingResults", "ExtractedContentBlocks", "DocumentChunks", "Documents", "DocumentVersions", "AuditLogs" })
        {
            long b = before.GetValueOrDefault(table), a = after.GetValueOrDefault(table);
            report.Line($"| {table} | {Size(b)} | {Size(a)} | {Size(a - b)} |");
        }

        long growth = after.Sum(p => p.Value) - before.Sum(p => p.Value);
        long processing = new[] { "ExtractedContentBlocks", "DocumentChunks", "DocumentProcessingResults", "DocumentProcessingJobs" }
            .Sum(t => after.GetValueOrDefault(t) - before.GetValueOrDefault(t));
        report.Line();
        report.Line(string.Concat(
            $"Total growth {Size(growth)} for {chunks:N0} chunks / {blocks:N0} blocks / {characters:N0} normalized characters (all generations). " +
            $"Processing tables: {(chunks == 0 ? 0 : processing / (double)chunks):N0} bytes per chunk, {(characters == 0 ? 0 : processing / (double)characters):0.00} bytes per normalized character " +
            "(text is stored twice — once in blocks, once in chunks — plus overlap, structure JSON and indexes)."));
        report.Line();
        report.StageB.Add(new { Growth = growth, Processing = processing, Chunks = chunks, Blocks = blocks, Characters = characters, Before = before, After = after });
    }

    /// <summary>Re-reads every published result from PostgreSQL and checks chunk exactness, hashes, structure and ground truth.</summary>
    private static async Task VerifyStoredAsync(BenchmarkHost host, List<Uploaded> all, Report report)
    {
        int results = 0, chunksChecked = 0, violations = 0, missingStructure = 0, found = 0, sentences = 0, duplicateActive;
        foreach (Uploaded upload in all.DistinctBy(u => u.VersionId))
        {
            var data = await host.WithDbAsync<(string Text, List<DocumentChunk> Chunks)?>(async db =>
            {
                DocumentProcessingResult? result = await db.ProcessingResults.AsNoTracking().SingleOrDefaultAsync(r => r.DocumentVersionId == upload.VersionId && r.IsActive);
                if (result is null)
                {
                    return null;
                }

                List<string> blocks = await db.ContentBlocks.AsNoTracking().Where(b => b.ResultId == result.Id).OrderBy(b => b.BlockIndex).Select(b => b.Text).ToListAsync();
                List<DocumentChunk> chunks = await db.DocumentChunks.AsNoTracking().Where(c => c.ResultId == result.Id).OrderBy(c => c.ChunkIndex).ToListAsync();
                return (Text: string.Join(NormalizedContent.BlockSeparator, blocks), Chunks: chunks);
            });
            if (data is null)
            {
                continue;
            }

            results++;
            foreach (DocumentChunk chunk in data.Value.Chunks)
            {
                chunksChecked++;
                bool ok = data.Value.Text[chunk.StartOffset..chunk.EndOffset] == chunk.Text &&
                          Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(chunk.Text))) == chunk.ContentHash &&
                          chunk.EstimatedTokenCount <= 800;
                violations += ok ? 0 : 1;
                missingStructure += chunk.Structure is null ? 1 : 0;
            }

            if (upload.Item.Truth is { } truth)
            {
                string flat = string.Join(' ', data.Value.Text.Split((char[])[' ', '\n'], StringSplitOptions.RemoveEmptyEntries));
                sentences += truth.Count;
                found += truth.Count(t => flat.Contains(t.Sentence, StringComparison.Ordinal));
            }
        }

        duplicateActive = await host.WithDbAsync(db => db.ProcessingResults.Where(r => r.IsActive).GroupBy(r => r.DocumentVersionId).CountAsync(g => g.Count() > 1));
        report.Line("### Stored results (re-read from PostgreSQL)");
        report.Line();
        report.Line(string.Create(CultureInfo.InvariantCulture,
            $"{results} active results, {chunksChecked:N0} chunks: {violations} chunk(s) whose text, offsets, SHA-256 or size did not verify; {missingStructure} without section structure; " +
            $"{duplicateActive} version(s) with more than one active result. Ground-truth sentences found in the stored text: {found:N0}/{sentences:N0}."));
        report.Line();
        report.StageB.Add(new { StoredResults = results, ChunksChecked = chunksChecked, violations, missingStructure, duplicateActive, found, sentences });
    }

    private static async Task DeterminismAsync(BenchmarkHost host, HttpClient client, List<Uploaded> all, int count, Report report)
    {
        List<Uploaded> sample = [.. all.Where(u => u.Item.ExpectedFailure is null).DistinctBy(u => u.Item.Name).Take(count)];
        int identical = 0;
        var watch = Stopwatch.StartNew();
        foreach (Uploaded upload in sample)
        {
            using HttpResponseMessage response = await client.PostAsync($"/api/v1/processing/versions/{upload.VersionId}/reprocess", null);
            if (response.StatusCode != HttpStatusCode.Accepted)
            {
                throw new InvalidOperationException($"Reprocess request failed: {(int)response.StatusCode}");
            }
        }

        await WaitForTerminalAsync(host, [.. sample.Select(s => s.VersionId)], TimeSpan.FromMinutes(20), generation: 2);
        foreach (Uploaded upload in sample)
        {
            List<string>[] generations = await host.WithDbAsync(async db =>
            {
                var results = await db.ProcessingResults.AsNoTracking().Where(r => r.DocumentVersionId == upload.VersionId).OrderBy(r => r.Generation).Select(r => r.Id).ToListAsync();
                var lists = new List<string>[results.Count];
                for (int i = 0; i < results.Count; i++)
                {
                    Guid id = results[i];
                    lists[i] = await db.DocumentChunks.AsNoTracking().Where(c => c.ResultId == id).OrderBy(c => c.ChunkIndex)
                        .Select(c => c.ContentHash + ":" + c.StartOffset + ":" + c.EndOffset).ToListAsync();
                }

                return lists;
            });
            identical += generations.Length >= 2 && generations[0].SequenceEqual(generations[^1]) ? 1 : 0;
        }

        report.Line("### Deterministic reprocessing");
        report.Line();
        report.Line(string.Create(CultureInfo.InvariantCulture,
            $"{sample.Count} completed versions reprocessed through `POST …/reprocess` (generation 2) in {watch.Elapsed.TotalSeconds:0.0} s: " +
            $"{identical}/{sample.Count} produced exactly the same chunk hashes and offsets as generation 1; generation 1 stays stored as history."));
        report.Line();
        report.StageB.Add(new { Reprocessed = sample.Count, Identical = identical });
    }

    /// <summary>Graceful shutdown in the middle of a batch, and recovery of jobs whose worker died (expired leases).</summary>
    private static async Task RecoveryAsync(string connectionString, string scratch, Guid category, List<CorpusItem> mixed, Report report)
    {
        report.Line("### Worker recovery");
        report.Line();

        // 1. Graceful stop mid-batch: running jobs are released without consuming an attempt; a new host finishes them.
        // Queue every upload with the worker off, then start the worker and stop the host as soon as work is in flight.
        var queue = new BenchmarkHost(connectionString, scratch, concurrency: 2, workerEnabled: false);
        HttpClient client = await queue.ClientAsync();
        List<CorpusItem> items = [.. Enumerable.Range(0, 12).Select(i => mixed[i % mixed.Count])];
        var versions = new List<Guid>();
        foreach (CorpusItem item in items)
        {
            versions.Add(await UploadAsync(client, category, item));
        }

        await queue.DisposeAsync();
        var first = new BenchmarkHost(connectionString, scratch, concurrency: 2, workerEnabled: true);
        await WaitUntilAsync(first, versions, jobs => jobs.Any(j => j.Status == ProcessingJobStatus.Processing || j.IsTerminal), TimeSpan.FromMinutes(5));
        await first.DisposeAsync(); // graceful host shutdown while jobs are queued or running
        List<DocumentProcessingJob> stopped = await LatestJobsAsync(connectionString, scratch, versions);
        var watch = Stopwatch.StartNew();
        var second = new BenchmarkHost(connectionString, scratch, concurrency: 2, workerEnabled: true);
        List<DocumentProcessingJob> finished = await WaitForTerminalAsync(second, versions, TimeSpan.FromMinutes(20));
        double resume = watch.Elapsed.TotalSeconds;
        int duplicate = await second.WithDbAsync(db => db.ProcessingResults.Where(r => r.IsActive).GroupBy(r => r.DocumentVersionId).CountAsync(g => g.Count() > 1));
        await second.DisposeAsync();
        report.Line(string.Create(CultureInfo.InvariantCulture,
            $"- Graceful stop: {versions.Count} uploads; host stopped after {stopped.Count(j => j.IsTerminal)} had finished " +
            $"({stopped.Count(j => j.Status == ProcessingJobStatus.Pending)} pending — jobs that were running were handed back to the queue —, {stopped.Count(j => j.Status == ProcessingJobStatus.Processing)} left in Processing). " +
            $"A new host completed the rest in {resume:0.0} s: {finished.Count(j => j.Status == ProcessingJobStatus.Completed)}/{versions.Count} completed, " +
            $"maximum attempts used {finished.Max(j => j.AttemptCount)}, {duplicate} duplicate active results."));

        // 2. Crash: jobs left Processing with an expired lease (a worker that died) are recovered and completed.
        var setup = new BenchmarkHost(connectionString, scratch, concurrency: 2, workerEnabled: false);
        client = await setup.ClientAsync();
        var crashed = new List<Guid>();
        foreach (CorpusItem item in items.Take(5))
        {
            crashed.Add(await UploadAsync(client, category, item));
        }

        await setup.WithDbAsync(db => db.Database.ExecuteSqlRawAsync(
            "UPDATE \"DocumentProcessingJobs\" SET \"Status\" = 'Processing', \"Stage\" = 'Extracting', \"AttemptCount\" = 1, " +
            "\"LeaseToken\" = gen_random_uuid(), \"LeaseExpiresAtUtc\" = now() - interval '1 minute', \"WorkerIdentifier\" = 'crashed-worker', " +
            "\"StartedAtUtc\" = now() - interval '2 minutes' WHERE \"Status\" = 'Pending'"));
        await setup.DisposeAsync();
        watch.Restart();
        var recovering = new BenchmarkHost(connectionString, scratch, concurrency: 2, workerEnabled: true);
        List<DocumentProcessingJob> recovered = await WaitForTerminalAsync(recovering, crashed, TimeSpan.FromMinutes(10));
        double recovery = watch.Elapsed.TotalSeconds;
        int audits = await recovering.WithDbAsync(db => db.AuditLogs.CountAsync(a => a.Action == "processing.recovered"));
        await recovering.DisposeAsync();
        report.Line(string.Create(CultureInfo.InvariantCulture,
            $"- Crash: {crashed.Count} jobs left `Processing` with expired leases (simulated dead worker). On start the worker recovered them " +
            $"({audits} `processing.recovered` audit records) and {recovered.Count(j => j.Status == ProcessingJobStatus.Completed)}/{crashed.Count} completed " +
            $"in {recovery:0.0} s, each on attempt {string.Join(", ", recovered.Select(j => j.AttemptCount).Distinct())}."));
        report.Line();
        report.StageB.Add(new { GracefulUploads = versions.Count, ResumeSeconds = resume, Crashed = crashed.Count, RecoverySeconds = recovery, audits });
    }

    // ------------------------------------------------------------------ helpers

    private static async Task<List<DocumentProcessingJob>> LatestJobsAsync(string connectionString, string scratch, List<Guid> versions)
    {
        var host = new BenchmarkHost(connectionString, scratch, concurrency: 1, workerEnabled: false);
        try
        {
            return await host.WithDbAsync(async db => (await db.ProcessingJobs.AsNoTracking().Where(j => versions.Contains(j.DocumentVersionId)).ToListAsync())
                .GroupBy(j => j.DocumentVersionId).Select(g => g.MaxBy(j => j.Generation)!).ToList());
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    private static async Task<List<DocumentProcessingJob>> WaitForTerminalAsync(BenchmarkHost host, List<Guid> versions, TimeSpan timeout, int generation = 1) =>
        await WaitUntilAsync(host, versions, jobs => jobs.Count == versions.Distinct().Count() && jobs.All(j => j.IsTerminal && j.Generation >= generation), timeout);

    private static async Task<List<DocumentProcessingJob>> WaitUntilAsync(BenchmarkHost host, List<Guid> versions, Func<List<DocumentProcessingJob>, bool> done, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        var distinct = versions.Distinct().ToList();
        while (true)
        {
            List<DocumentProcessingJob> latest = await host.WithDbAsync(async db => (await db.ProcessingJobs.AsNoTracking()
                    .Where(j => distinct.Contains(j.DocumentVersionId)).ToListAsync())
                .GroupBy(j => j.DocumentVersionId).Select(g => g.MaxBy(j => j.Generation)!).ToList());
            if (done(latest))
            {
                return latest;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Jobs did not finish: {latest.Count(j => !j.IsTerminal)} not terminal.");
            }

            await Task.Delay(100);
        }
    }

    private static async Task<Guid> UploadAsync(HttpClient client, Guid category, CorpusItem item)
    {
        using var form = new MultipartFormDataContent
        {
            { new StringContent(item.Name), "Title" },
            { new StringContent(category.ToString()), "CategoryId" },
            { new StringContent("Internal"), "Classification" }
        };
        var file = new ByteArrayContent(item.Content);
        file.Headers.ContentType = new MediaTypeHeaderValue(item.ContentType);
        form.Add(file, "File", item.FileName);
        using HttpResponseMessage response = await client.PostAsync("/api/v1/documents", form);
        if (response.StatusCode != HttpStatusCode.Created)
        {
            throw new InvalidOperationException($"Upload of {item.Name} failed: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }

        return (await response.Content.ReadFromJsonAsync<DocumentDetailsResponse>(Json))!.CurrentVersion!.Id;
    }

    private static async Task<Guid> CreateCategoryAsync(HttpClient client)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("/api/v1/categories", new CategoryRequest("Benchmark corpus", "Fictional and public documents"));
        return (await response.Content.ReadFromJsonAsync<CategoryResponse>(Json))!.Id;
    }

    private static async Task<Dictionary<string, long>> TableSizesAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT relname, pg_total_relation_size(relid) FROM pg_catalog.pg_statio_user_tables", connection);
        await using var reader = await command.ExecuteReaderAsync();
        var sizes = new Dictionary<string, long>();
        while (await reader.ReadAsync())
        {
            sizes[reader.GetString(0)] = reader.GetInt64(1);
        }

        return sizes;
    }

    internal static double Percentile(IReadOnlyList<double> sorted, int percentile) =>
        sorted.Count == 0 ? 0 : sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(percentile / 100.0 * sorted.Count) - 1 < 0 ? 0 : (int)Math.Ceiling(percentile / 100.0 * sorted.Count) - 1)];

    internal static int Percentile(IReadOnlyList<int> sorted, int percentile) =>
        sorted.Count == 0 ? 0 : (int)Percentile([.. sorted.Select(v => (double)v)], percentile);

    internal static string Size(long bytes) => bytes switch
    {
        >= 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1048576.0:0.0} MiB"),
        >= 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0} KiB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes} B")
    };

    // ------------------------------------------------------------------ host, database, sampling, report

    /// <summary>The real API (worker included) on the disposable database, configured like the integration tests.</summary>
    private sealed class BenchmarkHost(string connectionString, string scratch, int concurrency, bool workerEnabled)
        : WebApplicationFactory<SecurityPolicy.Api.Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:Database", connectionString);
            builder.UseSetting("App:PublicBaseUrl", "https://localhost:7001");
            builder.UseSetting("DataProtection:KeysPath", Path.Combine(scratch, "keys"));
            builder.UseSetting("DocumentStorage:RootPath", Path.Combine(scratch, "documents"));
            builder.UseSetting("Email:Enabled", "false");
            builder.UseSetting("RateLimiting:LoginPermitsPerMinute", "1000");
            builder.UseSetting("DocumentProcessing:Enabled", workerEnabled ? "true" : "false");
            builder.UseSetting("DocumentProcessing:MaximumConcurrentJobs", concurrency.ToString(CultureInfo.InvariantCulture));
            builder.UseSetting("DocumentProcessing:PollIntervalSeconds", "1");
            builder.UseSetting("DocumentProcessing:LeaseDurationSeconds", "30");
            builder.UseSetting("DocumentProcessing:RetryDelaySeconds", "1");
            builder.UseSetting("Logging:LogLevel:Default", "Warning");
            builder.ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                logging.AddProvider(new LogCounter());
            });
        }

        public async Task MigrateAsync() => await WithDbAsync(db => db.Database.MigrateAsync().ContinueWith(_ => 0));

        public async Task BootstrapAsync()
        {
            await using AsyncServiceScope scope = Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IAdministratorBootstrapper>()
                .BootstrapAsync("benchmark.admin@example.test", Password, "Benchmark", "Administrator", CancellationToken.None);
        }

        public async Task<HttpClient> ClientAsync()
        {
            HttpClient client = CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            client.Timeout = TimeSpan.FromMinutes(5);
            using HttpResponseMessage login = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest("benchmark.admin@example.test", Password));
            LoginResponse session = (await login.Content.ReadFromJsonAsync<LoginResponse>(Json))!;
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.SessionToken);
            return client;
        }

        public async Task<T> WithDbAsync<T>(Func<ApplicationDbContext, Task<T>> action)
        {
            await using AsyncServiceScope scope = Services.CreateAsyncScope();
            return await action(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
        }
    }

    private sealed class DisposablePostgres : IAsyncDisposable
    {
        public string Name { get; } = "spi-benchmark-" + Guid.NewGuid().ToString("N")[..10];
        public string ConnectionString { get; private set; } = string.Empty;
        public string ServerVersion { get; private set; } = string.Empty;

        public static async Task<DisposablePostgres> StartAsync()
        {
            var server = new DisposablePostgres();
            string password = "Bench" + Guid.NewGuid().ToString("N");
            Docker("run", "-d", "--name", server.Name, "-e", "POSTGRES_USER=bench", "-e", $"POSTGRES_PASSWORD={password}", "-e", "POSTGRES_DB=bench",
                "-p", "127.0.0.1::5432", "pgvector/pgvector:pg17-trixie");
            string port = Docker("port", server.Name, "5432/tcp").Trim().Split('\n')[0].Split(':')[^1];
            server.ConnectionString = $"Host=127.0.0.1;Port={port};Database=bench;Username=bench;Password={password};Include Error Detail=false";
            for (int i = 0; i < 120; i++)
            {
                try
                {
                    await using var connection = new NpgsqlConnection(server.ConnectionString);
                    await connection.OpenAsync();
                    server.ServerVersion = "PostgreSQL " + connection.ServerVersion;
                    return server;
                }
                catch (Exception exception) when (exception is NpgsqlException or IOException or System.Net.Sockets.SocketException)
                {
                    await Task.Delay(500);
                }
            }

            throw new TimeoutException("The disposable PostgreSQL container did not start.");
        }

        public ValueTask DisposeAsync()
        {
            NpgsqlConnection.ClearAllPools();
            Docker("rm", "-f", "-v", Name);
            return ValueTask.CompletedTask;
        }

        private static string Docker(params string[] arguments)
        {
            var info = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string argument in arguments)
            {
                info.ArgumentList.Add(argument);
            }

            using Process process = Process.Start(info)!;
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(120_000);
            return process.ExitCode == 0 ? output : throw new InvalidOperationException($"docker {arguments[0]} failed: {process.StandardError.ReadToEnd()}");
        }
    }

    /// <summary>Samples the working set and managed heap of this process every 100 ms.</summary>
    private sealed class MemorySampler : IDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private readonly Task loop;

        public MemorySampler() => loop = Task.Run(async () =>
        {
            using Process process = Process.GetCurrentProcess();
            while (!stop.IsCancellationRequested)
            {
                process.Refresh();
                PeakWorkingSet = Math.Max(PeakWorkingSet, process.WorkingSet64);
                PeakHeap = Math.Max(PeakHeap, GC.GetGCMemoryInfo().HeapSizeBytes);
                try
                {
                    await Task.Delay(100, stop.Token);
                }
                catch (OperationCanceledException)
                {
                }
            }
        });

        public long PeakWorkingSet { get; private set; }
        public long PeakHeap { get; private set; }

        public void Stop()
        {
            stop.Cancel();
            loop.Wait();
        }

        public void Dispose()
        {
            if (!stop.IsCancellationRequested)
            {
                Stop();
            }

            stop.Dispose();
        }
    }

    private sealed class Report(string folder)
    {
        private readonly StringBuilder markdown = new();
        public List<object> StageA { get; } = [];
        public List<object> StageB { get; } = [];
        private object? environment;

        public void Line(string text = "")
        {
            markdown.AppendLine(text);
            if (text.Length > 0)
            {
                Console.WriteLine(text);
            }
        }

        public void Environment(bool quick, string? publicFolder)
        {
            using Process process = Process.GetCurrentProcess();
            long memory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            environment = new
            {
                Os = RuntimeInformation.OSDescription,
                Cpu = System.Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? RuntimeInformation.ProcessArchitecture.ToString(),
                Cores = System.Environment.ProcessorCount,
                MemoryBytes = memory,
                Runtime = RuntimeInformation.FrameworkDescription,
                Gc = System.Runtime.GCSettings.IsServerGC ? "Server" : "Workstation",
                quick,
                publicFolder
            };
            Line("## Environment");
            Line();
            Line($"- OS: {RuntimeInformation.OSDescription}; CPU: {System.Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? RuntimeInformation.ProcessArchitecture.ToString()}; logical processors: {System.Environment.ProcessorCount}; memory available to .NET: {Size(memory)}");
            Line($"- Runtime: {RuntimeInformation.FrameworkDescription}, {(System.Runtime.GCSettings.IsServerGC ? "Server" : "Workstation")} GC, build {(IsDebug ? "Debug" : "Release")}; pipeline `{DocumentProcessingOptions.CurrentPipelineVersion}`; mode: {(quick ? "quick" : "full")}");
            Line();
        }

        private static bool IsDebug =>
#if DEBUG
            true;
#else
            false;
#endif

        public void Corpus(List<CorpusItem> corpus)
        {
            Line("## Corpus");
            Line();
            Line("| Document | Group | Type | Size | Ground truth sentences | Expected outcome |");
            Line("| --- | --- | --- | ---: | ---: | --- |");
            foreach (CorpusItem item in corpus)
            {
                Line($"| {item.Name} | {item.Group} | {(item.ContentType == EnterpriseFixtures.PdfType ? "PDF" : "DOCX")} | {Size(item.Content.Length)} | {item.Truth?.Count.ToString(CultureInfo.InvariantCulture) ?? "—"} | {item.ExpectedFailure ?? "Completed"} |");
            }

            Line();
        }

        public void Save()
        {
            File.WriteAllText(Path.Combine(folder, "benchmark.md"), markdown.ToString());
            File.WriteAllText(Path.Combine(folder, "benchmark.json"), JsonSerializer.Serialize(new { environment, StageA, StageB }, new JsonSerializerOptions { WriteIndented = true }));
        }
    }
}

/// <summary>A benchmark document. <see cref="Truth"/> is null for public documents (no ground truth).</summary>
public sealed record CorpusItem(string Name, string Group, string ContentType, string FileName, byte[] Content,
    IReadOnlyList<(string Sentence, string Section)>? Truth, string? ExpectedFailure = null);

/// <summary>The benchmark corpus: fictional generated documents in four groups, plus public documents from a folder.</summary>
public static class Corpus
{
    public static List<CorpusItem> Build(bool quick, string? publicFolder)
    {
        static CorpusItem From(GeneratedDocument d, string group) =>
            new(Path.GetFileNameWithoutExtension(d.Name), group, d.ContentType, d.Name, d.Content, d.Truth);

        var corpus = new List<CorpusItem>
        {
            new("password-policy", "small", EnterpriseFixtures.PdfType, "password-policy.pdf", PolicyFixtures.PasswordPolicyPdf(), null),
            new("observed-password-policy", "small", EnterpriseFixtures.PdfType, "observed.pdf", PolicyFixtures.ObservedPasswordPolicyPdf(), null),
            new("access-control-policy", "small", EnterpriseFixtures.DocxType, "access-control.docx", PolicyFixtures.AccessControlPolicyDocx(), null),
            new("arabic-policy", "small", EnterpriseFixtures.DocxType, "arabic.docx", PolicyFixtures.ArabicPolicyDocx(), null),
            From(EnterpriseFixtures.ControlCatalog(4, 5, "control-catalog-20.pdf"), "medium"),
            From(EnterpriseFixtures.IsmsStandard(name: "isms-standard.pdf"), "medium"),
            From(EnterpriseFixtures.RequirementsMatrixDocx(name: "requirements-matrix.docx"), "medium"),
            From(EnterpriseFixtures.MultiPageTablePdf(150, "table-150-rows.pdf"), "medium"),
            From(EnterpriseFixtures.TwoColumnPdf("two-column.pdf"), "medium"),
            new("encrypted", "failure", EnterpriseFixtures.PdfType, "encrypted.pdf", TestDocuments.EncryptedPdf(), null, "PasswordProtected"),
            new("damaged", "failure", EnterpriseFixtures.PdfType, "damaged.pdf", TestDocuments.CorruptPdf(), null, "InvalidDocument"),
            new("image-only", "failure", EnterpriseFixtures.PdfType, "scanned.pdf", TestDocuments.ImageOnlyPdf(3), null, "RequiresOcr")
        };
        if (TestDocuments.UnicodeFontPath is not null)
        {
            corpus.Insert(4, new("arabic-rtl-pdf", "small", EnterpriseFixtures.PdfType, "arabic.pdf", PolicyFixtures.ArabicPolicyPdf(), null));
        }

        corpus.Add(From(EnterpriseFixtures.ControlCatalog(12, quick ? 6 : 12, "control-catalog-large.pdf"), "large"));
        corpus.Add(From(EnterpriseFixtures.RequirementsMatrixDocx(12, 10, quick ? 300 : 1200, "requirements-matrix-large.docx"), "large"));
        if (publicFolder is not null && Directory.Exists(publicFolder))
        {
            foreach (string file in Directory.GetFiles(publicFolder, "*.pdf").Order())
            {
                corpus.Add(new(Path.GetFileNameWithoutExtension(file), "public", EnterpriseFixtures.PdfType, Path.GetFileName(file), File.ReadAllBytes(file), null));
            }
        }

        return corpus;
    }
}

/// <summary>Counts warning and error log entries of the in-process API host instead of printing them.</summary>
internal sealed class LogCounter : Microsoft.Extensions.Logging.ILoggerProvider
{
    private static int errors;
    private static int warnings;

    public static int Errors => errors;
    public static int Warnings => warnings;

    public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new Logger(categoryName);

    public void Dispose()
    {
    }

    public static List<string> Messages { get; } = [];

    private sealed class Logger(string categoryName) : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => logLevel >= Microsoft.Extensions.Logging.LogLevel.Warning;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= Microsoft.Extensions.Logging.LogLevel.Error)
            {
                Interlocked.Increment(ref errors);
                lock (Messages)
                {
                    if (Messages.Count < 20)
                    {
                        Messages.Add($"{categoryName}: {formatter(state, exception)} {exception?.GetType().Name}");
                    }
                }
            }
            else if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
            {
                Interlocked.Increment(ref warnings);
            }
        }
    }
}
