using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SecurityPolicy.Application.Indexing;
using SecurityPolicy.Contracts.Ai;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Domain.Ai;
using SecurityPolicy.IntegrationTests.Phase2;

namespace SecurityPolicy.IntegrationTests.Phase4;

/// <summary>Indexing lifecycle and administration with the background indexing worker running.</summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class IndexingLifecycleTests(PostgresServerFixture postgres) : Phase4TestBase(postgres)
{
    [DockerFact]
    public async Task AdministrationEndpointsAreAdministratorOnlyAndNeverExposeEndpointsOrSecrets()
    {
        using HttpClient admin = await Factory.AdminAsync();
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        foreach (string path in new[] { "/api/v1/ai/status", "/api/v1/ai/indexing/summary", "/api/v1/ai/indexing/versions", "/api/v1/ai/indexing/jobs" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await employee.GetAsync(path)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(path)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await employee.PostAsJsonAsync("/api/v1/ai/indexing/batch", new IndexingBatchRequest(10, "missing"))).StatusCode);
        string status = await (await admin.GetAsync("/api/v1/ai/status")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("11434", status, StringComparison.Ordinal);
        Assert.DoesNotContain("127.0.0.1", status, StringComparison.Ordinal);
        AiStatusResponse parsed = await (await admin.GetAsync("/api/v1/ai/status")).ReadAsync<AiStatusResponse>();
        Assert.True(parsed.Embedding.IsTestProvider);
        Assert.Equal(TestSpace, parsed.EmbeddingSpace);

        // Employees get a coarse, safe availability status only.
        AiAvailabilityResponse availability = await (await employee.GetAsync("/api/v1/assistant/availability")).ReadAsync<AiAvailabilityResponse>();
        Assert.True(availability.AssistantAvailable);
        Assert.True(availability.UsesTestProviders);
    }

    [DockerFact]
    public async Task RenamingADocumentMarksItsVectorsOutdatedAndReindexingReplacesThemWithoutDuplicates()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        DocumentDetailsResponse document = await IndexedPolicyAsync(admin, category, "Fictional Access Policy", "Internal",
            "Access rights are reviewed every quarter.", "Leavers lose access within 24 hours.");
        int chunks = await Factory.WithDbAsync(db => db.DocumentChunks.CountAsync(c => c.DocumentId == document.Id));
        string[] before = await Factory.WithDbAsync(db => db.ChunkEmbeddings.Where(e => e.DocumentId == document.Id).Select(e => e.InputHash).ToArrayAsync());

        using (HttpResponseMessage renamed = await admin.PutAsJsonAsync($"/api/v1/documents/{document.Id}",
                   new UpdateDocumentRequest("Fictional Access Control Policy", null, category, "Internal")))
        {
            Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        }

        PagedResponse<IndexingVersionResponse> outdated = await (await admin.GetAsync("/api/v1/ai/indexing/versions?state=Outdated"))
            .ReadAsync<PagedResponse<IndexingVersionResponse>>();
        Assert.Equal(document.Id, Assert.Single(outdated.Items).DocumentId);
        Assert.Equal(1, (await (await admin.GetAsync("/api/v1/ai/indexing/summary")).ReadAsync<IndexingSummaryResponse>()).OutdatedVersions);

        IndexingBatchResponse batch = await (await admin.PostAsJsonAsync("/api/v1/ai/indexing/batch", new IndexingBatchRequest(10, "outdated")))
            .ReadAsync<IndexingBatchResponse>();
        Assert.Equal(1, batch.Scheduled);
        await WaitForJobStateAsync(document.CurrentVersion!.Id, j => j.Trigger == EmbeddingJobTrigger.Reindex && j.Status == EmbeddingJobStatus.Completed);

        string[] after = await Factory.WithDbAsync(db => db.ChunkEmbeddings.Where(e => e.DocumentId == document.Id).Select(e => e.InputHash).ToArrayAsync());
        Assert.Equal(chunks, after.Length); // replaced, not duplicated
        Assert.Empty(after.Intersect(before)); // the title is part of every context header
        IndexingSummaryResponse summary = await (await admin.GetAsync("/api/v1/ai/indexing/summary")).ReadAsync<IndexingSummaryResponse>();
        Assert.Equal(0, summary.OutdatedVersions);
        Assert.Equal(1, summary.IndexedVersions);
    }

    [DockerFact]
    public async Task ReprocessingCreatesANewGenerationWhoseIdenticalInputsReuseExistingVectors()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        DocumentDetailsResponse document = await IndexedPolicyAsync(admin, category, "Fictional Backup Procedure", "Internal",
            "Daily backups are retained for 35 days.");
        Guid version = document.CurrentVersion!.Id;
        Assert.Equal(HttpStatusCode.Accepted, (await admin.PostAsync($"/api/v1/processing/versions/{version}/reprocess", null)).StatusCode);
        await WaitForJobAsync(version, j => j.Generation == 2 && j.IsTerminal);
        EmbeddingJob second = await WaitForJobStateAsync(version, j => j.Generation == 2 && j.Status == EmbeddingJobStatus.Completed);
        Assert.Equal(EmbeddingJobTrigger.Published, second.Trigger);
        Assert.Equal(second.ChunkCount, second.ReusedCount); // deterministic reprocessing: no new provider calls
        Assert.Equal(0, second.InputTokenCount);
        int generationTwoVectors = await Factory.WithDbAsync(db => db.ChunkEmbeddings.CountAsync(e => e.DocumentVersionId == version && e.Generation == 2));
        Assert.Equal(second.ChunkCount, generationTwoVectors);
    }

    [DockerFact]
    public async Task RetrievalDiagnosticsShowEveryScoreToAdministrators()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        await IndexedPolicyAsync(admin, category, "Fictional Control Catalogue", "Internal",
            "AC-2 ACCOUNT MANAGEMENT requires account reviews.", "AC-20 USE OF EXTERNAL SYSTEMS covers external systems.");
        RetrievalDiagnosticsResponse diagnostics = await (await admin.PostAsJsonAsync("/api/v1/ai/retrieval/diagnostics",
            new RetrievalDiagnosticsRequest("What does AC-2 require?"))).ReadAsync<RetrievalDiagnosticsResponse>();
        Assert.Contains("AC-2 (Control)", diagnostics.DetectedIdentifiers);
        Assert.True(diagnostics.SemanticSearchUsed);
        Assert.Equal("Exact", diagnostics.SemanticStrategy);
        RetrievalCandidateResponse top = diagnostics.Candidates[0];
        Assert.NotNull(top.IdentifierMatch);
        Assert.NotNull(top.SemanticSimilarity);
        Assert.True(top.Selected);
        Assert.True(diagnostics.AuthorizedChunks > 0);
    }
}

/// <summary>Queue behaviour with the indexing worker stopped, so job states can be driven deterministically.</summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class IndexingQueueTests(PostgresServerFixture postgres) : Phase4TestBase(postgres)
{
    protected override bool IndexingWorkerEnabled => false;

    [DockerFact]
    public async Task DuplicateJobsAreRefusedCancelledJobsCanBeRetriedAndExpiredLeasesAreRecovered()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        DocumentDetailsResponse document = await UploadAsync(admin, category, Policy("Fictional VPN Policy", "Remote staff must use the VPN."),
            "vpn.docx", Docx);
        Guid version = document.CurrentVersion!.Id;
        await WaitForTerminalAsync(version);
        EmbeddingJob published = await WaitForJobStateAsync(version, j => j.Status == EmbeddingJobStatus.Pending);
        Assert.Equal(EmbeddingJobTrigger.Published, published.Trigger); // created in the publication transaction

        using (HttpResponseMessage duplicate = await admin.PostAsync($"/api/v1/ai/indexing/versions/{version}", null))
        {
            Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        }

        IndexingJobResponse cancelled = await (await admin.PostAsync($"/api/v1/ai/indexing/jobs/{published.Id}/cancel", null)).ReadAsync<IndexingJobResponse>();
        Assert.Equal("Cancelled", cancelled.Status);
        Assert.True(cancelled.Actions.CanRetry);
        IndexingJobResponse retry = await (await admin.PostAsync($"/api/v1/ai/indexing/jobs/{published.Id}/retry", null)).ReadAsync<IndexingJobResponse>();
        Assert.Equal("Pending", retry.Status);
        Assert.Equal("Retry", retry.Trigger);

        // A worker claims the job and dies: lease expiry returns it to the queue (crash recovery).
        ClaimedEmbeddingJob claimed = (await InScopeAsync(sp => sp.GetRequiredService<IEmbeddingJobQueue>().ClaimNextAsync("test-worker", CancellationToken.None)))!;
        Assert.Equal(retry.Id, claimed.JobId);
        Assert.Null(await InScopeAsync(sp => sp.GetRequiredService<IEmbeddingJobQueue>().ClaimNextAsync("other", CancellationToken.None)));
        await Factory.WithDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE \"EmbeddingJobs\" SET \"LeaseExpiresAtUtc\" = now() - interval '1 minute' WHERE \"Id\" = {claimed.JobId}"));
        IReadOnlyList<RecoveredEmbeddingJob> recovered = await InScopeAsync(sp => sp.GetRequiredService<IEmbeddingJobQueue>().RecoverAbandonedAsync(CancellationToken.None));
        Assert.Equal(EmbeddingJobStatus.Pending, Assert.Single(recovered).NewStatus);
        EmbeddingJob afterRecovery = await Factory.WithDbAsync(db => db.EmbeddingJobs.AsNoTracking().SingleAsync(j => j.Id == claimed.JobId));
        Assert.Equal(EmbeddingFailureCode.Interrupted, afterRecovery.FailureCode);
        Assert.Null(afterRecovery.LeaseToken);

        // The stale worker can no longer report progress.
        Assert.False(await InScopeAsync(sp => sp.GetRequiredService<IEmbeddingJobQueue>()
            .ReportProgressAsync(claimed.JobId, claimed.LeaseToken, 1, 0, 0, CancellationToken.None)));

        // Recovery applies the retry back-off (1 s here); once available, running the job completes it idempotently.
        ClaimedEmbeddingJob? again = null;
        for (int i = 0; i < 50 && again is null; i++)
        {
            await Task.Delay(200);
            again = await InScopeAsync(sp => sp.GetRequiredService<IEmbeddingJobQueue>().ClaimNextAsync("test-worker", CancellationToken.None));
        }

        Assert.NotNull(again);
        Assert.Equal(IndexingOutcome.Completed, await InScopeAsync(sp => sp.GetRequiredService<IEmbeddingIndexer>().RunAsync(again, CancellationToken.None)));
        int chunks = await Factory.WithDbAsync(db => db.DocumentChunks.CountAsync(c => c.DocumentVersionId == version));
        Assert.Equal(chunks, await Factory.WithDbAsync(db => db.ChunkEmbeddings.CountAsync()));
    }

    [DockerFact]
    public async Task BatchIndexingSchedulesOnlyMissingCurrentVersionsInBoundedBatches()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        var versions = new List<Guid>();
        for (int i = 0; i < 3; i++)
        {
            DocumentDetailsResponse d = await UploadAsync(admin, category, Policy($"Fictional Policy {i}", $"Rule number {i} applies."), $"p{i}.docx", Docx);
            versions.Add(d.CurrentVersion!.Id);
        }

        foreach (Guid v in versions)
        {
            await WaitForTerminalAsync(v);
        }

        // Simulate documents processed before Phase 4: no indexing jobs at all.
        await Factory.WithDbAsync(db => db.EmbeddingJobs.ExecuteDeleteAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/v1/ai/indexing/batch", new IndexingBatchRequest(0, "missing"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/v1/ai/indexing/batch", new IndexingBatchRequest(2, "everything"))).StatusCode);
        IndexingBatchResponse first = await (await admin.PostAsJsonAsync("/api/v1/ai/indexing/batch", new IndexingBatchRequest(2, "missing"))).ReadAsync<IndexingBatchResponse>();
        Assert.Equal(2, first.Scheduled);
        Assert.Equal(1, first.RemainingEligible);
        IndexingBatchResponse second = await (await admin.PostAsJsonAsync("/api/v1/ai/indexing/batch", new IndexingBatchRequest(5, "missing"))).ReadAsync<IndexingBatchResponse>();
        Assert.Equal(1, second.Scheduled);
        Assert.Equal(0, second.RemainingEligible);
        Assert.Equal(3, await Factory.WithDbAsync(db => db.EmbeddingJobs.CountAsync(j => j.Trigger == EmbeddingJobTrigger.Batch)));
    }
}
