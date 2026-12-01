using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SecurityPolicy.Application.Documents;
using SecurityPolicy.Application.Processing;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Contracts.Processing;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Processing;
using SecurityPolicy.Infrastructure.Persistence;
using SecurityPolicy.IntegrationTests.Phase2;
using SecurityPolicy.Tests.Shared;

namespace SecurityPolicy.IntegrationTests.Phase3;

/// <summary>
/// Pipeline 2.0 (Phase 3 refinement) end to end: structure and citation metadata are persisted (jsonb) and served,
/// earlier generations stay valid, and outdated results are reprocessed only when an administrator asks.
/// </summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class ProcessingRefinementTests(PostgresServerFixture postgres) : ProcessingTestBase(postgres)
{
    private const string Category = "Information Security";

    private static async Task<ProcessingContentPageResponse<ChunkResponse>> ChunksAsync(HttpClient admin, Guid versionId, int? generation = null) =>
        await (await admin.GetAsync($"/api/v1/processing/versions/{versionId}/chunks?pageSize=50{(generation is { } g ? $"&generation={g}" : string.Empty)}"))
            .ReadAsync<ProcessingContentPageResponse<ChunkResponse>>();

    [DockerFact]
    public async Task WordPolicyIsPublishedWithSectionCitationsMetadataAndEmbeddingContext()
    {
        using HttpClient admin = await Factory.AdminAsync();
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin, Category), PolicyFixtures.AccessControlPolicyDocx(),
            "access-control.docx", Docx, title: "Employee Access Control Policy");
        Guid versionId = document.CurrentVersion!.Id;
        Assert.Equal(ProcessingJobStatus.Completed, (await WaitForTerminalAsync(versionId)).Status);

        var details = await (await admin.GetAsync($"/api/v1/processing/versions/{versionId}")).ReadAsync<ProcessingVersionDetailsResponse>();
        ProcessingResultResponse result = details.ActiveResult!;
        Assert.Equal(("Fictional Employee Access Control Policy", "FIC-SEC-005", "1.0", true, DocumentProcessingOptions.CurrentPipelineVersion),
            (result.DetectedTitle, result.DeclaredIdentifier, result.DeclaredVersion, result.IsCurrentPipeline, result.PipelineVersion));
        Assert.False(details.Summary.IsOutdated);

        var blocks = await (await admin.GetAsync($"/api/v1/processing/versions/{versionId}/blocks?pageSize=50"))
            .ReadAsync<ProcessingContentPageResponse<ContentBlockResponse>>();
        Assert.Equal(["Role | Access level | Approval"], blocks.Page.Items.Where(b => b.IsTableHeader).Select(b => b.Text));

        var chunks = await ChunksAsync(admin, versionId);
        Assert.Equal(
        [
            "Front matter, Paragraphs 1–4",
            "Section “Purpose”, Paragraphs 5–6",
            "Section “Scope”, Paragraphs 7–8",
            "Section “Access Permissions”, Paragraphs 9–13, Table 1, Rows 1–4",
            "Section “Account Termination”, Paragraphs 14–15",
            "Section “Policy Review”, Paragraphs 16–17"
        ], chunks.Page.Items.Select(c => c.SourceReference));

        // Structure round-trips through jsonb and matches the chunk text exactly.
        string normalized = string.Join("\n\n", blocks.Page.Items.OrderBy(b => b.BlockIndex).Select(b => b.Text));
        foreach (ChunkResponse chunk in chunks.Page.Items)
        {
            Assert.NotNull(chunk.Sections);
            Assert.Equal(chunk.StartOffset, chunk.Sections![0].StartOffset);
            Assert.Equal(chunk.EndOffset, chunk.Sections[^1].EndOffset);
            Assert.Single(chunk.Sections, s => s.IsPrimary);
            Assert.All(chunk.Sections, s => Assert.False(string.IsNullOrWhiteSpace(normalized[s.StartOffset..s.EndOffset])));
            Assert.Equal(chunk.StartOffset, chunk.ContentStartOffset);
            Assert.StartsWith("Document: Employee Access Control Policy\nDocument identifier: FIC-SEC-005\nCategory: Information Security\nVersion: 1 (the document states version 1.0)",
                chunk.ContextHeader, StringComparison.Ordinal);
            Assert.DoesNotContain("Document:", chunk.Text, StringComparison.Ordinal); // the context never enters the source text
        }

        ChunkResponse permissions = chunks.Page.Items[3];
        ChunkTableResponse table = Assert.Single(permissions.Tables!);
        Assert.Equal((1, 1, 4, true, "Role | Access level | Approval"), (table.TableIndex, table.FirstRowIndex, table.LastRowIndex, table.HeaderInChunk, table.HeaderText));
        Assert.EndsWith("Section: Access Permissions", permissions.ContextHeader, StringComparison.Ordinal);

        string json = await Factory.WithDbAsync(db => db.Database
            .SqlQuery<string>($"SELECT \"Structure\"::text AS \"Value\" FROM \"DocumentChunks\" WHERE \"ChunkIndex\" = 3").SingleAsync());
        Assert.Contains("\"primarySectionIndex\"", json, StringComparison.Ordinal);
        Assert.Contains("\"headerText\": \"Role | Access level | Approval\"", json, StringComparison.Ordinal);

        // Parent-child retrieval: a chunk's section expands to that section's stored blocks, nothing duplicated.
        Guid adminId = await Factory.WithDbAsync(db => db.Users.Select(u => u.Id).SingleAsync());
        List<string> parent = await InScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<ApplicationDbContext>();
            DocumentChunk chunk = await RetrievalQueries.RetrievableChunks(db, new AccessSubject(adminId, true, [])).SingleAsync(c => c.ChunkIndex == 4);
            return await RetrievalQueries.SectionBlocks(db, chunk, chunk.Structure!.Sections[0]).Select(b => b.Text).ToListAsync();
        });
        Assert.Equal("Account Termination", parent[0]);
        Assert.Equal(2, parent.Count);
    }

    [DockerFact]
    public async Task EarlierPipelineResultsStayValidAndAreReprocessedOnlyOnRequest()
    {
        using HttpClient admin = await Factory.AdminAsync();
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin), PolicyFixtures.PasswordPolicyPdf(), "password.pdf", Pdf);
        Guid versionId = document.CurrentVersion!.Id;
        await WaitForTerminalAsync(versionId);

        // Turn the published generation into what pipeline 1.0 stored: no structure, no detected metadata.
        await Factory.WithDbAsync(async db =>
        {
            await db.Database.ExecuteSqlRawAsync("UPDATE \"DocumentProcessingJobs\" SET \"PipelineVersion\" = 'spi-pipeline-1.0'");
            await db.Database.ExecuteSqlRawAsync("UPDATE \"DocumentProcessingResults\" SET \"PipelineVersion\" = 'spi-pipeline-1.0', \"DetectedTitle\" = NULL, \"DeclaredIdentifier\" = NULL, \"DeclaredVersion\" = NULL");
            return await db.Database.ExecuteSqlRawAsync("UPDATE \"DocumentChunks\" SET \"PipelineVersion\" = 'spi-pipeline-1.0', \"Structure\" = NULL");
        });

        // The old generation is still served and citable.
        var old = await ChunksAsync(admin, versionId);
        Assert.All(old.Page.Items, c =>
        {
            Assert.Null(c.Sections);
            Assert.Null(c.Tables);
            Assert.Equal("spi-pipeline-1.0", c.PipelineVersion);
            Assert.StartsWith("Page ", c.SourceReference, StringComparison.Ordinal);
            Assert.NotNull(c.ContextHeader);
        });

        var summary = await (await admin.GetAsync("/api/v1/processing/summary")).ReadAsync<ProcessingSummaryResponse>();
        Assert.Equal((1, DocumentProcessingOptions.CurrentPipelineVersion), (summary.OutdatedResults, summary.PipelineVersion));
        var details = await (await admin.GetAsync($"/api/v1/processing/versions/{versionId}")).ReadAsync<ProcessingVersionDetailsResponse>();
        Assert.True(details.Summary.IsOutdated);
        Assert.False(details.ActiveResult!.IsCurrentPipeline);
        var preview = await (await admin.GetAsync("/api/v1/processing/backfill")).ReadAsync<BackfillPreviewResponse>();
        Assert.Equal((0, 1, 1), (preview.EligibleCurrentVersions, preview.OutdatedCurrentVersions, preview.OutdatedAllVersions));

        // Nothing is reprocessed automatically.
        await Task.Delay(1500);
        Assert.Equal(1, await Factory.WithDbAsync(db => db.ProcessingJobs.CountAsync()));

        // Unprocessed-backfill mode does not touch processed versions; the explicit mode does.
        var unprocessed = await (await admin.PostAsJsonAsync("/api/v1/processing/backfill", new BackfillRequest(10, true))).ReadAsync<BackfillResponse>();
        Assert.Equal(0, unprocessed.Scheduled);
        var reprocess = await (await admin.PostAsJsonAsync("/api/v1/processing/backfill", new BackfillRequest(10, true, ReprocessOutdated: true))).ReadAsync<BackfillResponse>();
        Assert.Equal((1, 0, true), (reprocess.Scheduled, reprocess.RemainingEligible, reprocess.ReprocessOutdated));
        DocumentProcessingJob job = await WaitForTerminalAsync(versionId, generation: 2);
        Assert.Equal((ProcessingJobStatus.Completed, ProcessingTrigger.Reprocess, DocumentProcessingOptions.CurrentPipelineVersion), (job.Status, job.Trigger, job.PipelineVersion));

        var results = await Factory.WithDbAsync(db => db.ProcessingResults.Where(r => r.DocumentVersionId == versionId).OrderBy(r => r.Generation).ToListAsync());
        Assert.Equal([(1, false, "spi-pipeline-1.0"), (2, true, DocumentProcessingOptions.CurrentPipelineVersion)], results.Select(r => (r.Generation, r.IsActive, r.PipelineVersion)));
        Assert.Equal(("FIC-SEC-002", "2.0"), (results[1].DeclaredIdentifier, results[1].DeclaredVersion));

        var current = await ChunksAsync(admin, versionId);
        Assert.All(current.Page.Items, c => Assert.NotNull(c.Sections));
        Assert.Contains(current.Page.Items, c => c.SourceReference == "Page 1, Sections “2. Password Requirements”, “2.1 Multi-Factor Authentication”");
        var history = await ChunksAsync(admin, versionId, generation: 1);
        Assert.False(history.IsActiveResult);
        Assert.Equal(old.Page.Items.Select(c => c.ContentHash), history.Page.Items.Select(c => c.ContentHash)); // history is unchanged

        Assert.Equal(1, await Factory.WithDbAsync(db => db.ProcessingResults.CountAsync(r => r.DocumentVersionId == versionId && r.IsActive)));
        var again = await (await admin.PostAsJsonAsync("/api/v1/processing/backfill", new BackfillRequest(10, true, ReprocessOutdated: true))).ReadAsync<BackfillResponse>();
        Assert.Equal(0, again.Scheduled);
        var audit = await Factory.WithDbAsync(db => db.AuditLogs.Where(a => a.Action == AuditActions.ProcessingBackfillScheduled).ToListAsync());
        Assert.Contains(audit, a => a.Metadata!["mode"] == "reprocess_outdated" && a.Metadata["scheduled"] == "1");
    }

    [DockerFact]
    public async Task ObservedEndMarkerAndInlineMetadataAreHandledEndToEnd()
    {
        // The owner's manual-test scenario: version 2 of "Password Management Policy" in category "Security".
        using HttpClient admin = await Factory.AdminAsync();
        DocumentDetailsResponse v1 = await UploadAsync(admin, await CategoryAsync(admin, "Security"), PolicyFixtures.PasswordPolicyPdf(),
            "password-policy.pdf", Pdf, title: "Password Management Policy");
        await WaitForTerminalAsync(v1.CurrentVersion!.Id);
        DocumentDetailsResponse v2 = await UploadVersionAsync(admin, v1.Id, PolicyFixtures.ObservedPasswordPolicyPdf(), "password-policy-v2.pdf", Pdf);
        Guid versionId = v2.CurrentVersion!.Id;
        Assert.Equal(ProcessingJobStatus.Completed, (await WaitForTerminalAsync(versionId)).Status);

        var details = await (await admin.GetAsync($"/api/v1/processing/versions/{versionId}")).ReadAsync<ProcessingVersionDetailsResponse>();
        Assert.Equal(("Password Management Policy", "POL-SEC-001", "1.0"),
            (details.ActiveResult!.DetectedTitle, details.ActiveResult.DeclaredIdentifier, details.ActiveResult.DeclaredVersion));

        var blocks = await (await admin.GetAsync($"/api/v1/processing/versions/{versionId}/blocks?pageSize=50"))
            .ReadAsync<ProcessingContentPageResponse<ContentBlockResponse>>();
        ContentBlockResponse marker = Assert.Single(blocks.Page.Items, b => b.Text == "End of Policy — POL-SEC-001");
        Assert.Equal(("Paragraph", null, "4. Policy Review"), (marker.BlockType, marker.HeadingLevel, marker.SectionHeading));

        var chunks = await ChunksAsync(admin, versionId);
        Assert.DoesNotContain(chunks.Page.Items, c => c.Sections!.Any(s => s.Heading?.StartsWith("End of", StringComparison.Ordinal) == true));
        Assert.DoesNotContain(chunks.Page.Items, c => c.SourceReference.Contains("End of", StringComparison.Ordinal));
        ChunkResponse requirements = Assert.Single(chunks.Page.Items, c => c.SectionHeading == "2. Password Requirements");
        Assert.Equal(
            "Document: Password Management Policy\n" +
            "Document identifier: POL-SEC-001\n" +
            "Category: Security\n" +
            "Version: 2 (the document states version 1.0)\n" +
            "Section: 2. Password Requirements", requirements.ContextHeader);
    }

    [DockerFact]
    public async Task ArabicWordPolicyIsProcessedInReadingOrder()
    {
        using HttpClient admin = await Factory.AdminAsync();
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin), PolicyFixtures.ArabicPolicyDocx(), "arabic.docx", Docx);
        Guid versionId = document.CurrentVersion!.Id;
        Assert.Equal(ProcessingJobStatus.Completed, (await WaitForTerminalAsync(versionId)).Status);

        var text = await (await admin.GetAsync($"/api/v1/processing/versions/{versionId}/preview")).ReadAsync<TextPreviewResponse>();
        Assert.StartsWith("سياسة أمن المعلومات التجريبية", text.Text, StringComparison.Ordinal);
        var chunks = await ChunksAsync(admin, versionId);
        Assert.Equal("Section “2. كلمات المرور”, Paragraphs 5–7", chunks.Page.Items[2].SourceReference);
        Assert.Contains("Document identifier: FIC-AR-001", chunks.Page.Items[2].ContextHeader, StringComparison.Ordinal);
    }

    [DockerFact]
    public async Task EmployeesCannotReadChunkCitationMetadataOrRequestReprocessing()
    {
        using HttpClient admin = await Factory.AdminAsync();
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin), PolicyFixtures.AccessControlPolicyDocx(), "acl.docx", Docx,
            classification: "Public");
        Guid versionId = document.CurrentVersion!.Id;
        await WaitForTerminalAsync(versionId);

        // Even for a Public document, sections, table headers and the embedding context are administrator-only.
        using HttpResponseMessage chunks = await employee.GetAsync($"/api/v1/processing/versions/{versionId}/chunks");
        Assert.Equal(HttpStatusCode.Forbidden, chunks.StatusCode);
        string body = await chunks.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Account Termination", body, StringComparison.Ordinal);
        Assert.DoesNotContain("FIC-SEC-005", body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await employee.PostAsJsonAsync("/api/v1/processing/backfill", new BackfillRequest(5, true, ReprocessOutdated: true))).StatusCode);
        Assert.Equal(1, await Factory.WithDbAsync(db => db.ProcessingJobs.CountAsync()));
    }
}
