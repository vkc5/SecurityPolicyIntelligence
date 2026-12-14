using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SecurityPolicy.Application.Processing;
using SecurityPolicy.Application.Ai;
using SecurityPolicy.Contracts.Ai;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Contracts.Processing;
using SecurityPolicy.Domain.Ai;
using SecurityPolicy.Domain.Processing;
using SecurityPolicy.IntegrationTests.Phase2;
using SecurityPolicy.IntegrationTests.Phase3;
using SecurityPolicy.Tests.Shared;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace SecurityPolicy.IntegrationTests.Phase4;

/// <summary>Deterministic OCR stand-in: recognizes every requested page as the configured lines (or simulates a failure).</summary>
public sealed class FakeOcrEngine : IOcrEngine
{
    public Func<int, IReadOnlyList<OcrLine>> Lines { get; set; } = page => [new($"Fictional scanned rule on page {page}: visitors must be escorted at all times.", 88, 1, 1, 0.1, 0.4, 0.9, 0.42)];
    public OcrFailureKind Failure { get; set; }
    public List<int> Requested { get; } = [];

    public (bool Available, string? Reason) CheckAvailability() => (true, null);

    public Task<OcrEngineResult> RecognizeAsync(ReadOnlyMemory<byte> pdf, IReadOnlyList<int> pages, CancellationToken cancellationToken)
    {
        Requested.AddRange(pages);
        return Task.FromResult(Failure != OcrFailureKind.None
            ? new OcrEngineResult("Fake OCR", [], Failure, 5)
            : new OcrEngineResult("Fake OCR", [.. pages.Select(p => new OcrPageResult(p, Lines(p), 88, 5))], OcrFailureKind.None, 5));
    }
}

/// <summary>OCR through the processing pipeline with a deterministic engine: provenance, coverage, citations, failures.</summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class OcrPipelineTests(PostgresServerFixture postgres) : Phase4TestBase(postgres)
{
    private readonly FakeOcrEngine engine = new();

    protected override void Configure(IWebHostBuilder builder)
    {
        base.Configure(builder);
        builder.UseSetting("DocumentProcessing:Ocr:Enabled", "true");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IOcrEngine>();
            services.AddSingleton<IOcrEngine>(engine);
        });
    }

    [DockerFact]
    public async Task ImagePagesAreRecognizedAndTheirTextIsCitedAsOcrText()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        DocumentDetailsResponse document = await UploadAsync(admin, category, TestDocuments.ImageBodyPdf(), "scanned.pdf", Pdf, "Internal", "Fictional Image Controls");
        Assert.Equal(ProcessingJobStatus.Completed, (await WaitForTerminalAsync(document.CurrentVersion!.Id)).Status);
        await WaitForIndexedAsync(document.CurrentVersion.Id);
        Assert.Equal([2, 3], engine.Requested); // only the image pages, never the text pages

        var details = await (await admin.GetAsync($"/api/v1/processing/versions/{document.CurrentVersion.Id}")).ReadAsync<ProcessingVersionDetailsResponse>();
        ProcessingResultResponse result = details.ActiveResult!;
        Assert.Equal(("Completed", "Full", "Fake OCR"), (result.OcrStatus, result.TextCoverage, result.OcrEngine));
        Assert.Equal([2, 3], result.OcrPages);
        Assert.Equal([2, 3], result.PagesRequiringOcr); // detection is kept: the pages are images, their text is OCR text
        Assert.Equal(88, result.OcrMeanConfidence);
        Assert.Contains(result.Warnings, w => w.Contains("recognized by OCR (pages 2, 3)", StringComparison.Ordinal));

        List<ExtractedContentBlock> blocks = await Factory.WithDbAsync(db => db.ContentBlocks.Where(b => b.ResultId == result.Id).OrderBy(b => b.BlockIndex).ToListAsync());
        Assert.All(blocks.Where(b => b.PageNumber is 1 or 4), b => Assert.Null(b.OcrConfidence)); // file text keeps no OCR mark
        Assert.Equal(2, blocks.Count(b => b.OcrConfidence == 88));
        Assert.Single(blocks, b => b.Text.Contains("Fictional Agency Cybersecurity Controls", StringComparison.Ordinal)); // header not duplicated
        List<DocumentChunk> chunks = await Factory.WithDbAsync(db => db.DocumentChunks.Where(c => c.ResultId == result.Id).ToListAsync());
        Assert.Contains(chunks, c => c.IsOcrDerived && c.OcrConfidence == 88 && c.Text.Contains("page 2: visitors must be escorted", StringComparison.Ordinal));

        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        var requests = new List<ChatCompletionRequest>();
        Chat.Override = request => { requests.Add(request); return null; };
        AskQuestionResponse answer = await AskNewAsync(employee, "Must visitors be escorted according to the fictional scanned rule?");
        Assert.Equal("Answered", answer.Answer.Status);
        Assert.Contains(answer.Answer.Citations, c => c.IsOcrDerived && c.OcrConfidence == 88);
        string content = requests[^1].Messages[0].Content;
        JsonNode input = JsonNode.Parse(content[(content.IndexOf('\n', StringComparison.Ordinal) + 1)..])!;
        Assert.Contains(input["evidence"]!.AsArray(), e => e!["ocr_text"]?.GetValue<bool>() == true);
    }

    [DockerFact]
    public async Task AnOcrFailureNeverFailsProcessingAndIsReported()
    {
        engine.Failure = OcrFailureKind.Timeout;
        using HttpClient admin = await Factory.AdminAsync();
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin), TestDocuments.ImageBodyPdf(), "scanned.pdf", Pdf, "Internal", "Fictional Image Controls");
        Assert.Equal(ProcessingJobStatus.Completed, (await WaitForTerminalAsync(document.CurrentVersion!.Id)).Status);

        var details = await (await admin.GetAsync($"/api/v1/processing/versions/{document.CurrentVersion.Id}")).ReadAsync<ProcessingVersionDetailsResponse>();
        ProcessingResultResponse result = details.ActiveResult!;
        Assert.Equal(("Failed", "ImageBased"), (result.OcrStatus, result.TextCoverage));
        Assert.Contains(result.Warnings, w => w.Contains("exceeded its time limit", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("are not searchable (OCR did not recognize them): 2, 3.", StringComparison.Ordinal));
    }
}

/// <summary>OCR enabled but the worker is missing: the status says so and the file text is still published.</summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class OcrUnavailableTests(PostgresServerFixture postgres) : ProcessingTestBase(postgres)
{
    protected override void Configure(IWebHostBuilder builder)
    {
        base.Configure(builder);
        builder.UseSetting("DocumentProcessing:Ocr:Enabled", "true");
        builder.UseSetting("DocumentProcessing:Ocr:WorkerPath", Path.Combine(Path.GetTempPath(), "no-such-folder", "SecurityPolicy.OcrWorker.dll"));
    }

    [DockerFact]
    public async Task AMissingEngineIsReportedAsUnavailable()
    {
        using HttpClient admin = await Factory.AdminAsync();
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin), TestDocuments.ImageBodyPdf(), "scanned.pdf", Pdf, title: "Fictional Image Controls");
        Assert.Equal(ProcessingJobStatus.Completed, (await WaitForTerminalAsync(document.CurrentVersion!.Id)).Status);
        var details = await (await admin.GetAsync($"/api/v1/processing/versions/{document.CurrentVersion.Id}")).ReadAsync<ProcessingVersionDetailsResponse>();
        Assert.Equal("Unavailable", details.ActiveResult!.OcrStatus);
        Assert.Contains(details.ActiveResult.Warnings, w => w.Contains("OCR is not available: the OCR worker", StringComparison.Ordinal));
        Assert.Contains(details.ActiveResult.Warnings, w => w.Contains("the OCR engine or its language data is not installed", StringComparison.Ordinal));
    }
}

/// <summary>Runs only when the OCR worker is built and English Tesseract data is installed (SPI_REQUIRE_OCR=true fails instead of skipping).</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class OcrFactAttribute : FactAttribute
{
    public OcrFactAttribute()
    {
        bool required = Environment.GetEnvironmentVariable("SPI_REQUIRE_OCR") == "true";
        if (!RealOcrTests.EngineInstalled(out string reason) && !required)
        {
            Skip = $"Local OCR not installed ({reason}). Run scripts/Initialize-Ocr.ps1; set SPI_REQUIRE_OCR=true to fail instead of skip.";
        }
        else if (!DisposablePostgres.IsDockerAvailable(out string docker) && !DisposablePostgres.DockerRequired)
        {
            Skip = $"Docker unavailable ({docker}).";
        }
    }
}

/// <summary>The real out-of-process engine (PDFium + Tesseract) on a simulated scan of a fictional page.</summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class RealOcrTests(PostgresServerFixture postgres) : ProcessingTestBase(postgres)
{
    internal static string WorkerDll
    {
        get
        {
            DirectoryInfo? dir = new(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SecurityPolicyIntelligence.sln")))
            {
                dir = dir.Parent;
            }

            // Same build configuration as this test assembly (CI builds Release; a hard-coded Debug path skipped the test there).
            string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Debug";
            return dir is null ? string.Empty : Path.Combine(dir.FullName, "src", "SecurityPolicy.OcrWorker", "bin", configuration, "net9.0", "SecurityPolicy.OcrWorker.dll");
        }
    }

    internal static bool EngineInstalled(out string reason)
    {
        reason = !File.Exists(WorkerDll) ? "worker not built"
            : !File.Exists(Path.Combine(OcrOptions.DefaultTessdataPath, "eng.traineddata")) ? "eng.traineddata missing"
            : string.Empty;
        return reason.Length == 0;
    }

    protected override void Configure(IWebHostBuilder builder)
    {
        base.Configure(builder);
        builder.UseSetting("DocumentProcessing:Ocr:Enabled", "true");
        builder.UseSetting("DocumentProcessing:Ocr:WorkerPath", WorkerDll);
        builder.UseSetting("DocumentProcessing:Ocr:Languages", "eng");
    }

    /// <summary>A fictional policy page rendered to an image and placed in a new PDF as its only content: a "scan".</summary>
    private static byte[] ScannedPdf(params string[] lines)
    {
        var text = new PdfDocumentBuilder();
        PdfDocumentBuilder.AddedFont font = text.AddStandard14Font(Standard14Font.Helvetica);
        PdfPageBuilder page = text.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
        for (int i = 0; i < lines.Length; i++)
        {
            page.AddText(lines[i], 14, new PdfPoint(60, 640 - (i * 26)), font);
        }

        using var png = new MemoryStream();
#pragma warning disable CA1416 // test hosts are Windows or Linux
        PDFtoImage.Conversion.SavePng(png, text.Build(), 0, null, new PDFtoImage.RenderOptions(Dpi: 200));
#pragma warning restore CA1416
        var scan = new PdfDocumentBuilder();
        scan.AddPage(UglyToad.PdfPig.Content.PageSize.A4).AddPng(png.ToArray(), new PdfRectangle(0, 0, 595, 842));
        return scan.Build();
    }

    [OcrFact]
    public async Task AScannedPageIsRecognizedLocallyWithPageMappingAndConfidence()
    {
        using HttpClient admin = await Factory.AdminAsync();
        byte[] pdf = ScannedPdf("Fictional Visitor Policy", "Visitors must be escorted at all times.", "Badges must be returned at reception.");
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin), pdf, "scan.pdf", Pdf, title: "Fictional Visitor Policy");
        Assert.Equal(ProcessingJobStatus.Completed, (await WaitForTerminalAsync(document.CurrentVersion!.Id, seconds: 180)).Status);

        var details = await (await admin.GetAsync($"/api/v1/processing/versions/{document.CurrentVersion.Id}")).ReadAsync<ProcessingVersionDetailsResponse>();
        ProcessingResultResponse result = details.ActiveResult!;
        Assert.Equal(("Completed", "Full"), (result.OcrStatus, result.TextCoverage));
        Assert.Equal([1], result.OcrPages);
        Assert.True(result.OcrMeanConfidence > 80, $"confidence {result.OcrMeanConfidence}");
        Assert.StartsWith("Tesseract 5", result.OcrEngine, StringComparison.Ordinal);

        List<DocumentChunk> chunks = await Factory.WithDbAsync(db => db.DocumentChunks.Where(c => c.ResultId == result.Id).ToListAsync());
        DocumentChunk chunk = Assert.Single(chunks);
        Assert.Contains("Visitors must be escorted at all times.", chunk.Text, StringComparison.Ordinal);
        Assert.Contains("Badges must be returned at reception.", chunk.Text, StringComparison.Ordinal);
        Assert.Equal((1, 1), (chunk.StartPage, chunk.EndPage));
        Assert.True(chunk.IsOcrDerived);
    }
}
