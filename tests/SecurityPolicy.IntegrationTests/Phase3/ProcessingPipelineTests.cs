using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SecurityPolicy.Application.Documents;
using SecurityPolicy.Application.Processing;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Contracts.Processing;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Processing;
using SecurityPolicy.IntegrationTests.Phase2;
using SecurityPolicy.Tests.Shared;

namespace SecurityPolicy.IntegrationTests.Phase3;

/// <summary>End-to-end processing through the real API, background worker and an isolated PostgreSQL database.</summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class ProcessingPipelineTests(PostgresServerFixture postgres) : ProcessingTestBase(postgres)
{
    [DockerFact]
    public async Task PdfUploadIsProcessedIntoCitationReadyChunks()
    {
        using HttpClient admin = await Factory.AdminAsync();
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin), PolicyPdf("Orion"), "password-policy.pdf", Pdf);
        Guid versionId = document.CurrentVersion!.Id;

        DocumentProcessingJob job = await WaitForTerminalAsync(versionId);
        Assert.Equal((ProcessingJobStatus.Completed, ProcessingStage.Completed, 1, ProcessingTrigger.Upload),
            (job.Status, job.Stage, job.AttemptCount, job.Trigger));

        var details = await (await admin.GetAsync($"/api/v1/processing/versions/{versionId}")).ReadAsync<ProcessingVersionDetailsResponse>();
        ProcessingResultResponse result = details.ActiveResult!;
        Assert.Equal((2, "PdfPig", 1), (result.PageCount!.Value, result.ExtractionEngine, result.Generation));
        Assert.True(result.ChunkCount >= 1 && result.ContentBlockCount >= 6);

        var blocks = await (await admin.GetAsync($"/api/v1/processing/versions/{versionId}/blocks?pageSize=50"))
            .ReadAsync<ProcessingContentPageResponse<ContentBlockResponse>>();
        ContentBlockResponse rotation = Assert.Single(blocks.Page.Items, b => b.Text == "3.2 Password Rotation");
        Assert.Equal(("Heading", 2), (rotation.BlockType, rotation.PageNumber!.Value));
        ContentBlockResponse ninety = Assert.Single(blocks.Page.Items, b => b.Text.Contains("every 90 days", StringComparison.Ordinal));
        Assert.Equal(2, ninety.PageNumber);
        Assert.Equal("3.2 Password Rotation", ninety.SectionHeading);

        var chunks = await (await admin.GetAsync($"/api/v1/processing/versions/{versionId}/chunks")).ReadAsync<ProcessingContentPageResponse<ChunkResponse>>();
        Assert.Equal(result.ChunkCount, chunks.Page.TotalCount);
        // Pipeline 2.0: the title and its introduction (front matter), "2.1" and "3.2" are separate top-level units,
        // each cited with its own page and section instead of one chunk labelled with the first heading.
        Assert.Equal(["Page 1, Front matter", "Page 1, Section “2.1 Multi-factor authentication”", "Page 2, Section “3.2 Password Rotation”"],
            chunks.Page.Items.Select(c => c.SourceReference));
        ChunkResponse rotationChunk = chunks.Page.Items[2];
        Assert.Equal((2, 2), (rotationChunk.StartPage!.Value, rotationChunk.EndPage!.Value));
        ChunkSectionResponse rotationSection = Assert.Single(rotationChunk.Sections!);
        Assert.Equal(["Orion Password Management Policy", "3.2 Password Rotation"], rotationSection.HeadingPath);
        Assert.True(rotationSection.IsPrimary);
        Assert.Contains("Section: 3.2 Password Rotation", rotationChunk.ContextHeader, StringComparison.Ordinal);
        Assert.Equal(("Orion Password Management Policy", DocumentProcessingOptions.CurrentPipelineVersion), (result.DetectedTitle, result.PipelineVersion));

        // Chunks are verifiable: their text is the normalized text between their offsets, rebuilt from the blocks.
        string normalized = string.Join("\n\n", blocks.Page.Items.OrderBy(b => b.BlockIndex).Select(b => b.Text));
        Assert.All(chunks.Page.Items, c => Assert.Equal(normalized[c.StartOffset..c.EndOffset], c.Text));
        Assert.All(chunks.Page.Items, c => Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(c.Text))), c.ContentHash));

        var preview = await (await admin.GetAsync($"/api/v1/processing/versions/{versionId}/preview")).ReadAsync<TextPreviewResponse>();
        Assert.StartsWith("Orion Password Management Policy", preview.Text, StringComparison.Ordinal);
        Assert.False(preview.Truncated);

        var actions = await Factory.WithDbAsync(db => db.AuditLogs.Where(a => a.Action.StartsWith("processing.")).ToListAsync());
        Assert.Contains(actions, a => a.Action == AuditActions.ProcessingScheduled && a.ActorEmail == "admin@example.test");
        Assert.Contains(actions, a => a.Action == AuditActions.ProcessingStarted && a.ActorEmail == "system");
        Assert.Contains(actions, a => a.Action == AuditActions.ProcessingCompleted && a.Metadata!["versionId"] == versionId.ToString());
        Assert.DoesNotContain(actions, a => a.Metadata!.Values.Any(v => v != null && v.Contains("Passwords must", StringComparison.Ordinal)));
        Assert.DoesNotContain(Factory.Logs.Messages, m => m.Contains("Passwords must", StringComparison.Ordinal) || m.Contains("Orion Password", StringComparison.Ordinal));
    }

    [DockerFact]
    public async Task DocxUploadExtractsHeadingsParagraphsAndTablesWithStructuralReferences()
    {
        using HttpClient admin = await Factory.AdminAsync();
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin), PolicyDocx(), "access-control.docx", Docx);
        Guid versionId = document.CurrentVersion!.Id;
        Assert.Equal(ProcessingJobStatus.Completed, (await WaitForTerminalAsync(versionId)).Status);

        var blocks = await (await admin.GetAsync($"/api/v1/processing/versions/{versionId}/blocks")).ReadAsync<ProcessingContentPageResponse<ContentBlockResponse>>();
        Assert.All(blocks.Page.Items, b => Assert.Null(b.PageNumber));
        Assert.Equal(["Heading", "Paragraph", "Heading", "ListItem", "TableRow", "TableRow", "Paragraph"], blocks.Page.Items.Select(b => b.BlockType));
        ContentBlockResponse row = blocks.Page.Items[5];
        Assert.Equal(("Quarterly access review | IT Security", 1, 2), (row.Text, row.TableIndex!.Value, row.RowIndex!.Value));
        Assert.Equal(["Fictional Access Control Policy", "4.1 Account provisioning"], row.HeadingPath);

        var details = await (await admin.GetAsync($"/api/v1/processing/versions/{versionId}")).ReadAsync<ProcessingVersionDetailsResponse>();
        Assert.Null(details.ActiveResult!.PageCount);
        var chunks = await (await admin.GetAsync($"/api/v1/processing/versions/{versionId}/chunks")).ReadAsync<ProcessingContentPageResponse<ChunkResponse>>();
        Assert.Equal(2, chunks.Page.Items.Count);
        Assert.All(chunks.Page.Items, c => Assert.Null(c.StartPage));
        Assert.Equal("Front matter, Paragraphs 1–2", chunks.Page.Items[0].SourceReference);
        ChunkResponse chunk = chunks.Page.Items[1];
        Assert.Equal((3, 5), (chunk.FirstParagraphIndex!.Value, chunk.LastParagraphIndex!.Value));
        Assert.Equal("Section “4.1 Account provisioning”, Paragraphs 3–5, Table 1, Rows 1–2", chunk.SourceReference);
        ChunkTableResponse table = Assert.Single(chunk.Tables!);
        Assert.Equal((1, 2, 1, true), (table.FirstRowIndex, table.LastRowIndex, table.HeaderRowIndex!.Value, table.HeaderInChunk));
        Assert.True(blocks.Page.Items[4].IsTableHeader); // "Control | Owner" reads as column labels
        Assert.False(blocks.Page.Items[5].IsTableHeader);
    }

    [DockerFact]
    public async Task ScannedPdfRequiresOcrIsNotRetriedAndStaysDownloadable()
    {
        using HttpClient admin = await Factory.AdminAsync();
        byte[] scanned = TestDocuments.ImageOnlyPdf(2);
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin), scanned, "scanned.pdf", Pdf);
        DocumentProcessingJob job = await WaitForTerminalAsync(document.CurrentVersion!.Id);

        Assert.Equal((ProcessingJobStatus.RequiresOcr, ProcessingFailureCode.RequiresOcr, 1), (job.Status, job.FailureCode!.Value, job.AttemptCount));
        Assert.Null(job.ResultId);
        Assert.False(await Factory.WithDbAsync(db => db.ProcessingResults.AnyAsync()));
        Assert.Contains(await Factory.WithDbAsync(db => db.AuditLogs.Select(a => a.Action).ToListAsync()), a => a == AuditActions.ProcessingOcrRequired);
        Assert.Equal(scanned, await (await admin.GetAsync($"/api/v1/documents/{document.Id}/content")).Content.ReadAsByteArrayAsync());
    }

    [DockerFact]
    public async Task MixedPdfIsCompletedWithPagesNeedingOcrReported()
    {
        using HttpClient admin = await Factory.AdminAsync();
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin),
            TestDocuments.MixedPdf("Visitors must sign in at reception."), "mixed.pdf", Pdf);
        Assert.Equal(ProcessingJobStatus.Completed, (await WaitForTerminalAsync(document.CurrentVersion!.Id)).Status);
        var details = await (await admin.GetAsync($"/api/v1/processing/versions/{document.CurrentVersion.Id}")).ReadAsync<ProcessingVersionDetailsResponse>();
        Assert.Equal([2], details.ActiveResult!.PagesRequiringOcr);
        Assert.Contains(details.ActiveResult.Warnings, w => w.Contains("are not searchable (OCR is disabled in the configuration)", StringComparison.Ordinal));
        Assert.Equal("Disabled", details.ActiveResult.OcrStatus);
        Assert.Equal(TextCoverage.ImageBased, details.ActiveResult.TextCoverage); // 1 of 2 pages
    }

    [DockerTheory]
    [InlineData("damaged.pdf", Pdf, ProcessingFailureCode.InvalidDocument)]
    [InlineData("protected.pdf", Pdf, ProcessingFailureCode.PasswordProtected)]
    [InlineData("empty.docx", Docx, ProcessingFailureCode.NoExtractableText)]
    public async Task PermanentFailuresAreNotRetriedAndTheFileStaysAvailable(string fileName, string contentType, ProcessingFailureCode expected)
    {
        byte[] content = expected switch
        {
            ProcessingFailureCode.InvalidDocument => SampleFiles.Pdf("passes upload validation but has no pages"),
            ProcessingFailureCode.PasswordProtected => TestDocuments.EncryptedPdf(),
            _ => TestDocuments.Docx()
        };
        using HttpClient admin = await Factory.AdminAsync();
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin), content, fileName, contentType);
        DocumentProcessingJob job = await WaitForTerminalAsync(document.CurrentVersion!.Id);

        Assert.Equal((ProcessingJobStatus.Failed, expected, 1), (job.Status, job.FailureCode!.Value, job.AttemptCount));
        Assert.DoesNotContain("Exception", job.SafeFailureMessage!, StringComparison.Ordinal);
        Assert.Equal(content, await (await admin.GetAsync($"/api/v1/documents/{document.Id}/content")).Content.ReadAsByteArrayAsync());
        var row = await (await admin.GetAsync($"/api/v1/processing/versions/{document.CurrentVersion.Id}")).ReadAsync<ProcessingVersionDetailsResponse>();
        Assert.True(row.Summary.Actions.CanRetry);
        Assert.False(row.Summary.Actions.CanReprocess);
    }

    [DockerFact]
    public async Task NewVersionIsProcessedIndependentlyAndOnlyTheCurrentVersionIsRetrievable()
    {
        using HttpClient admin = await Factory.AdminAsync();
        DocumentDetailsResponse v1 = await UploadAsync(admin, await CategoryAsync(admin), PolicyPdf("Alpha"), "policy.pdf", Pdf);
        Guid v1Id = v1.CurrentVersion!.Id;
        await WaitForTerminalAsync(v1Id);
        DocumentDetailsResponse v2 = await UploadVersionAsync(admin, v1.Id, PolicyDocx("Beta"), "policy-v2.docx", Docx);
        Guid v2Id = v2.CurrentVersion!.Id;
        DocumentProcessingJob job = await WaitForTerminalAsync(v2Id);
        Assert.Equal((ProcessingJobStatus.Completed, ProcessingTrigger.NewVersion), (job.Status, job.Trigger));

        // Both versions keep their own active result; old content is never re-labelled as the new version.
        var results = await Factory.WithDbAsync(db => db.ProcessingResults.Where(r => r.IsActive).ToListAsync());
        Assert.Equal(new[] { v1Id, v2Id }.Order(), results.Select(r => r.DocumentVersionId).Order());
        var v1Preview = await (await admin.GetAsync($"/api/v1/processing/versions/{v1Id}/preview")).ReadAsync<TextPreviewResponse>();
        Assert.StartsWith("Alpha", v1Preview.Text, StringComparison.Ordinal);

        // The Phase 4 retrieval query returns only chunks of the current version's active result.
        Guid adminId = await Factory.WithDbAsync(db => db.Users.Select(u => u.Id).SingleAsync());
        List<DocumentChunk> retrievable = await InScopeAsync(sp => RetrievalQueries.RetrievableChunks(
            sp.GetRequiredService<Infrastructure.Persistence.ApplicationDbContext>(), new AccessSubject(adminId, true, [])).ToListAsync());
        Assert.NotEmpty(retrievable);
        Assert.All(retrievable, c => Assert.Equal(v2Id, c.DocumentVersionId));
        Assert.All(retrievable, c => Assert.Equal(v1.Id, c.DocumentId));
    }

    [DockerFact]
    public async Task ReprocessingPublishesANewGenerationWithoutDuplicateActiveChunks()
    {
        using HttpClient admin = await Factory.AdminAsync();
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin), PolicyPdf(), "policy.pdf", Pdf);
        Guid versionId = document.CurrentVersion!.Id;
        await WaitForTerminalAsync(versionId);
        int firstChunks = await Factory.WithDbAsync(db => db.DocumentChunks.CountAsync());

        using HttpResponseMessage reprocess = await admin.PostAsync($"/api/v1/processing/versions/{versionId}/reprocess", null);
        Assert.Equal(HttpStatusCode.Accepted, reprocess.StatusCode);
        Assert.Equal(2, (await reprocess.ReadAsync<ProcessingJobResponse>()).Generation);
        Assert.Equal(ProcessingJobStatus.Completed, (await WaitForTerminalAsync(versionId, generation: 2)).Status);

        var results = await Factory.WithDbAsync(db => db.ProcessingResults.Where(r => r.DocumentVersionId == versionId).OrderBy(r => r.Generation).ToListAsync());
        Assert.Equal([false, true], results.Select(r => r.IsActive));
        Assert.NotNull(results[0].SupersededAtUtc);
        int activeChunks = await Factory.WithDbAsync(db => db.DocumentChunks.CountAsync(c => db.ProcessingResults.Any(r => r.Id == c.ResultId && r.IsActive)));
        Assert.Equal(firstChunks, activeChunks);
        Assert.Equal(results[1].ChunkCount, activeChunks);
        var chunks = await (await admin.GetAsync($"/api/v1/processing/versions/{versionId}/chunks")).ReadAsync<ProcessingContentPageResponse<ChunkResponse>>();
        Assert.All(chunks.Page.Items, c => Assert.Equal(2, c.Generation));
        // Earlier generations remain inspectable by number.
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"/api/v1/processing/versions/{versionId}/chunks?generation=1")).StatusCode);
    }

    [DockerFact]
    public async Task FailedReprocessingKeepsThePreviousValidResultActive()
    {
        using HttpClient admin = await Factory.AdminAsync();
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin), PolicyPdf(), "policy.pdf", Pdf);
        Guid versionId = document.CurrentVersion!.Id;
        await WaitForTerminalAsync(versionId);

        // Tamper with the stored file: reprocessing must refuse it (integrity check) without touching generation 1.
        string identifier = await Factory.WithDbAsync(db => db.DocumentVersions.Where(v => v.Id == versionId).Select(v => v.StoredFileIdentifier).SingleAsync());
        await File.WriteAllBytesAsync(Path.Combine(Factory.StorageRoot, identifier[..2], identifier + ".bin"), PolicyPdf("Tampered"));
        Assert.Equal(HttpStatusCode.Accepted, (await admin.PostAsync($"/api/v1/processing/versions/{versionId}/reprocess", null)).StatusCode);
        DocumentProcessingJob failed = await WaitForTerminalAsync(versionId, generation: 2);

        Assert.Equal((ProcessingJobStatus.Failed, ProcessingFailureCode.IntegrityCheckFailed), (failed.Status, failed.FailureCode!.Value));
        var details = await (await admin.GetAsync($"/api/v1/processing/versions/{versionId}")).ReadAsync<ProcessingVersionDetailsResponse>();
        Assert.Equal(1, details.ActiveResult!.Generation);
        Assert.Equal("Failed", details.Summary.Status);
        var preview = await (await admin.GetAsync($"/api/v1/processing/versions/{versionId}/preview")).ReadAsync<TextPreviewResponse>();
        Assert.StartsWith("Fictional", preview.Text, StringComparison.Ordinal);
    }

    [DockerFact]
    public async Task ArchivedDocumentsCannotBeScheduledAndAreNotRetrievableForEmployees()
    {
        using HttpClient admin = await Factory.AdminAsync();
        var (employeeId, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin), PolicyPdf(), "policy.pdf", Pdf, "Public");
        Guid versionId = document.CurrentVersion!.Id;
        await WaitForTerminalAsync(versionId);
        Guid employeeRole = await Factory.WithDbAsync(db => db.UserRoles.Where(r => r.UserId == employeeId).Select(r => r.RoleId).SingleAsync());
        var subject = new AccessSubject(employeeId, false, [employeeRole]);
        Assert.NotEmpty(await InScopeAsync(sp => RetrievalQueries.RetrievableChunks(sp.GetRequiredService<Infrastructure.Persistence.ApplicationDbContext>(), subject).ToListAsync()));
        Assert.Equal("Indexed", (await (await employee.GetAsync($"/api/v1/documents/{document.Id}/availability")).ReadAsync<DocumentAvailabilityResponse>()).Status);

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/v1/documents/{document.Id}/archive", null)).StatusCode);
        using HttpResponseMessage reprocess = await admin.PostAsync($"/api/v1/processing/versions/{versionId}/reprocess", null);
        Assert.Equal(HttpStatusCode.Conflict, reprocess.StatusCode);
        Assert.Equal("document_archived", await reprocess.ProblemCodeAsync());
        Assert.Empty(await InScopeAsync(sp => RetrievalQueries.RetrievableChunks(sp.GetRequiredService<Infrastructure.Persistence.ApplicationDbContext>(), subject).ToListAsync()));
        Assert.Equal(HttpStatusCode.NotFound, (await employee.GetAsync($"/api/v1/documents/{document.Id}/availability")).StatusCode);
    }
}

/// <summary>Retry behaviour with an extractor that always fails transiently.</summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class ProcessingRetryTests(PostgresServerFixture postgres) : ProcessingTestBase(postgres)
{
    private sealed class FlakyExtractor : IDocumentTextExtractor
    {
        public bool CanExtract(string contentType) => true;

        public RawExtraction Extract(ReadOnlyMemory<byte> content, ExtractionLimits limits, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Simulated transient parser failure containing SECRET-DOCUMENT-TEXT.");
    }

    protected override void Configure(IWebHostBuilder builder)
    {
        base.Configure(builder);
        builder.UseSetting("DocumentProcessing:MaximumAttempts", "2");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDocumentTextExtractor>();
            services.AddSingleton<IDocumentTextExtractor>(new FlakyExtractor());
        });
    }

    [DockerFact]
    public async Task RetryableFailuresAreRetriedUntilTheAttemptLimitThenFail()
    {
        using HttpClient admin = await Factory.AdminAsync();
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin), PolicyPdf(), "policy.pdf", Pdf);
        DocumentProcessingJob job = await WaitForTerminalAsync(document.CurrentVersion!.Id, seconds: 45);

        Assert.Equal((ProcessingJobStatus.Failed, ProcessingFailureCode.UnexpectedFailure, 2), (job.Status, job.FailureCode!.Value, job.AttemptCount));
        var failures = await Factory.WithDbAsync(db => db.AuditLogs.Where(a => a.Action == AuditActions.ProcessingFailed).OrderBy(a => a.Id).ToListAsync());
        Assert.Equal(["True", "False"], failures.Select(f => f.Metadata!["willRetry"]));
        // Exception messages from parsers are never logged or stored (they can quote document content).
        Assert.DoesNotContain(Factory.Logs.Messages, m => m.Contains("SECRET-DOCUMENT-TEXT", StringComparison.Ordinal));
        Assert.DoesNotContain("SECRET-DOCUMENT-TEXT", job.SafeFailureMessage!, StringComparison.Ordinal);

        // An administrator retry creates a fresh job (next generation) with a new attempt budget.
        using HttpResponseMessage retry = await admin.PostAsync($"/api/v1/processing/versions/{document.CurrentVersion.Id}/retry", null);
        Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
        var retried = await retry.ReadAsync<ProcessingJobResponse>();
        Assert.Equal((2, "Retry", 0), (retried.Generation, retried.Trigger, retried.AttemptCount));
    }
}
