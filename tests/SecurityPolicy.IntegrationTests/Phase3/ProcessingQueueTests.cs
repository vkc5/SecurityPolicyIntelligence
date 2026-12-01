using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SecurityPolicy.Application.Processing;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Contracts.Processing;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Processing;
using SecurityPolicy.IntegrationTests.Phase2;

namespace SecurityPolicy.IntegrationTests.Phase3;

/// <summary>The durable PostgreSQL queue, driven directly (worker disabled) to control timing.</summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class ProcessingQueueTests(PostgresServerFixture postgres) : ProcessingTestBase(postgres)
{
    protected override bool WorkerEnabled => false;

    protected override void Configure(IWebHostBuilder builder)
    {
        base.Configure(builder);
        builder.UseSetting("DocumentProcessing:MaximumAttempts", "2");
    }

    [DockerFact]
    public async Task UploadsCreateDurablePendingJobsWhileTheWorkerIsDisabled()
    {
        using HttpClient admin = await Factory.AdminAsync();
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin), PolicyPdf(), "policy.pdf", Pdf);
        DocumentProcessingJob job = await Factory.WithDbAsync(db => db.ProcessingJobs.SingleAsync());
        Assert.Equal((document.CurrentVersion!.Id, document.Id, ProcessingJobStatus.Pending, ProcessingStage.Waiting, 1, 0),
            (job.DocumentVersionId, job.DocumentId, job.Status, job.Stage, job.Generation, job.AttemptCount));
        Assert.Equal(DocumentProcessingOptions.CurrentPipelineVersion, job.PipelineVersion);

        var summary = await (await admin.GetAsync("/api/v1/processing/summary")).ReadAsync<ProcessingSummaryResponse>();
        Assert.Equal((1, 1, 0, false), (summary.TotalVersions, summary.Pending, summary.Completed, summary.WorkerEnabled));
        var list = await (await admin.GetAsync("/api/v1/processing/versions?status=Pending")).ReadAsync<SecurityPolicy.Contracts.Common.PagedResponse<ProcessingVersionRowResponse>>();
        ProcessingVersionRowResponse row = Assert.Single(list.Items);
        Assert.Equal(("Pending", "Waiting", true, false), (row.Status, row.Stage, row.Actions.CanCancel, row.Actions.CanReprocess));
        var documents = await (await admin.GetAsync("/api/v1/documents")).ReadAsync<SecurityPolicy.Contracts.Common.PagedResponse<DocumentSummaryResponse>>();
        Assert.Equal("Pending", Assert.Single(documents.Items).ProcessingStatus);
    }

    [DockerFact]
    public async Task ConcurrentWorkersNeverClaimTheSameJob()
    {
        using HttpClient admin = await Factory.AdminAsync();
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin), PolicyPdf(), "policy.pdf", Pdf);
        for (int i = 2; i <= 12; i++)
        {
            await UploadVersionAsync(admin, document.Id, PolicyPdf($"Version {i}"), $"policy-{i}.pdf", Pdf);
        }

        Assert.Equal(12, await Factory.WithDbAsync(db => db.ProcessingJobs.CountAsync(j => j.Status == ProcessingJobStatus.Pending)));
        var claimed = new ConcurrentBag<Guid>();
        await Task.WhenAll(Enumerable.Range(0, 6).Select(worker => Task.Run(async () =>
        {
            while (await ClaimAsync($"worker-{worker}") is { } job)
            {
                claimed.Add(job.JobId);
            }
        })));

        Assert.Equal(12, claimed.Count);
        Assert.Equal(12, claimed.Distinct().Count());
        var jobs = await Factory.WithDbAsync(db => db.ProcessingJobs.ToListAsync());
        Assert.All(jobs, j => Assert.Equal((ProcessingJobStatus.Processing, 1), (j.Status, j.AttemptCount)));
        Assert.Equal(12, jobs.Select(j => j.LeaseToken).Distinct().Count());
    }

    [DockerFact]
    public async Task DuplicateActiveJobsArePreventedByTheApiAndTheDatabase()
    {
        using HttpClient admin = await Factory.AdminAsync();
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin), PolicyPdf(), "policy.pdf", Pdf);
        Guid versionId = document.CurrentVersion!.Id;
        foreach (string action in new[] { "schedule", "retry", "reprocess" })
        {
            using HttpResponseMessage response = await admin.PostAsync($"/api/v1/processing/versions/{versionId}/{action}", null);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("processing_state_conflict", await response.ProblemCodeAsync());
        }

        // Even a direct insert of a second queued job for the same version violates the filtered unique index.
        await Assert.ThrowsAsync<DbUpdateException>(() => Factory.WithDbAsync(async db =>
        {
            db.ProcessingJobs.Add(new DocumentProcessingJob(document.Id, versionId, 2, ProcessingTrigger.Schedule, 3, "test", null, DateTimeOffset.UtcNow));
            return await db.SaveChangesAsync();
        }));
        Assert.Equal(1, await Factory.WithDbAsync(db => db.ProcessingJobs.CountAsync()));
    }

    [DockerFact]
    public async Task ExpiredLeasesAreRecoveredThenFailedWhenAttemptsAreExhausted()
    {
        using HttpClient admin = await Factory.AdminAsync();
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin), PolicyPdf(), "policy.pdf", Pdf);
        ClaimedJob first = (await ClaimAsync())!;
        Assert.Empty(await InScopeAsync(sp => sp.GetRequiredService<IProcessingJobQueue>().RecoverAbandonedAsync(CancellationToken.None)));

        await ExpireLeaseAsync(first.JobId);
        RecoveredJob recovered = Assert.Single(await InScopeAsync(sp => sp.GetRequiredService<IProcessingJobQueue>().RecoverAbandonedAsync(CancellationToken.None)));
        Assert.Equal(ProcessingJobStatus.Pending, recovered.NewStatus);
        DocumentProcessingJob pending = await Factory.WithDbAsync(db => db.ProcessingJobs.AsNoTracking().SingleAsync());
        Assert.Equal((ProcessingFailureCode.ProcessingInterrupted, 1, (Guid?)null), (pending.FailureCode!.Value, pending.AttemptCount, pending.LeaseToken));

        await Factory.WithDbAsync(db => db.Database.ExecuteSqlRawAsync("UPDATE \"DocumentProcessingJobs\" SET \"AvailableAtUtc\" = now() - interval '1 second'"));
        ClaimedJob second = (await ClaimAsync())!;
        Assert.Equal(2, second.AttemptCount);
        await ExpireLeaseAsync(second.JobId);
        Assert.Equal(ProcessingJobStatus.Failed,
            Assert.Single(await InScopeAsync(sp => sp.GetRequiredService<IProcessingJobQueue>().RecoverAbandonedAsync(CancellationToken.None))).NewStatus);
        Assert.Null(await ClaimAsync()); // no infinite retry loop
    }

    [DockerFact]
    public async Task AStaleWorkerCannotPublishAfterLosingItsLease()
    {
        using HttpClient admin = await Factory.AdminAsync();
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin), PolicyPdf(), "policy.pdf", Pdf);
        ClaimedJob stale = (await ClaimAsync("slow-worker"))!;
        await ExpireLeaseAsync(stale.JobId);
        await InScopeAsync(sp => sp.GetRequiredService<IProcessingJobQueue>().RecoverAbandonedAsync(CancellationToken.None));
        await Factory.WithDbAsync(db => db.Database.ExecuteSqlRawAsync("UPDATE \"DocumentProcessingJobs\" SET \"AvailableAtUtc\" = now() - interval '1 second'"));
        ClaimedJob current = (await ClaimAsync("new-worker"))!;
        Assert.Equal(stale.JobId, current.JobId);

        Assert.Equal(ProcessingOutcome.LeaseLost, await ProcessAsync(stale));
        Assert.False(await Factory.WithDbAsync(db => db.ProcessingResults.AnyAsync()));
        Assert.False(await Factory.WithDbAsync(db => db.DocumentChunks.AnyAsync()));

        Assert.Equal(ProcessingOutcome.Completed, await ProcessAsync(current));
        DocumentProcessingJob job = await Factory.WithDbAsync(db => db.ProcessingJobs.AsNoTracking().SingleAsync());
        Assert.Equal((ProcessingJobStatus.Completed, 2), (job.Status, job.AttemptCount));
        Assert.Equal(1, await Factory.WithDbAsync(db => db.ProcessingResults.CountAsync()));

        // Processing the same job again is idempotent: no second result, no duplicate chunks.
        int chunks = await Factory.WithDbAsync(db => db.DocumentChunks.CountAsync());
        Assert.Equal(ProcessingOutcome.LeaseLost, await ProcessAsync(current));
        Assert.Equal(chunks, await Factory.WithDbAsync(db => db.DocumentChunks.CountAsync()));
    }

    [DockerFact]
    public async Task PendingJobsCanBeCancelledButRunningJobsCannot()
    {
        using HttpClient admin = await Factory.AdminAsync();
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin), PolicyPdf(), "policy.pdf", Pdf);
        Guid versionId = document.CurrentVersion!.Id;
        Guid jobId = await Factory.WithDbAsync(db => db.ProcessingJobs.Select(j => j.Id).SingleAsync());

        using HttpResponseMessage cancelled = await admin.PostAsync($"/api/v1/processing/jobs/{jobId}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        Assert.Equal("Cancelled", (await cancelled.ReadAsync<ProcessingJobResponse>()).Status);
        Assert.Null(await ClaimAsync()); // cancelled jobs are never claimed
        Assert.Contains(await Factory.WithDbAsync(db => db.AuditLogs.Select(a => a.Action).ToListAsync()), a => a == AuditActions.ProcessingCancelled);

        using HttpResponseMessage retry = await admin.PostAsync($"/api/v1/processing/versions/{versionId}/retry", null);
        Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
        ClaimedJob running = (await ClaimAsync())!;
        using HttpResponseMessage refused = await admin.PostAsync($"/api/v1/processing/jobs/{running.JobId}/cancel", null);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(ProcessingJobStatus.Processing, await Factory.WithDbAsync(db => db.ProcessingJobs.Where(j => j.Id == running.JobId).Select(j => j.Status).SingleAsync()));
    }

    [DockerFact]
    public async Task GracefulShutdownReleasesAJobWithoutConsumingAnAttempt()
    {
        using HttpClient admin = await Factory.AdminAsync();
        await UploadAsync(admin, await CategoryAsync(admin), PolicyPdf(), "policy.pdf", Pdf);
        ClaimedJob job = (await ClaimAsync())!;
        await InScopeAsync(async sp =>
        {
            await sp.GetRequiredService<IProcessingJobQueue>().ReleaseAsync(job.JobId, job.LeaseToken, CancellationToken.None);
            return true;
        });
        DocumentProcessingJob released = await Factory.WithDbAsync(db => db.ProcessingJobs.AsNoTracking().SingleAsync());
        Assert.Equal((ProcessingJobStatus.Pending, 0, (Guid?)null), (released.Status, released.AttemptCount, released.LeaseToken));
    }
}

/// <summary>Administrator-controlled backfill of versions that were uploaded before processing existed.</summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class ProcessingBackfillTests(PostgresServerFixture postgres) : ProcessingTestBase(postgres)
{
    protected override bool WorkerEnabled => false;

    protected override void Configure(IWebHostBuilder builder)
    {
        base.Configure(builder);
        // Simulates Phase 2 data: uploads without processing jobs.
        builder.UseSetting("DocumentProcessing:ScheduleOnUpload", "false");
    }

    [DockerFact]
    public async Task BackfillSchedulesOnlyEligibleVersionsInBoundedBatchesWithoutDuplicates()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        DocumentDetailsResponse a = await UploadAsync(admin, category, PolicyPdf("A"), "a.pdf", Pdf);
        await UploadVersionAsync(admin, a.Id, PolicyPdf("A2"), "a2.pdf", Pdf);
        await UploadAsync(admin, category, PolicyDocx("B"), "b.docx", Docx);
        DocumentDetailsResponse archived = await UploadAsync(admin, category, PolicyPdf("C"), "c.pdf", Pdf);
        await admin.PostAsync($"/api/v1/documents/{archived.Id}/archive", null);
        Assert.False(await Factory.WithDbAsync(db => db.ProcessingJobs.AnyAsync()));

        var preview = await (await admin.GetAsync("/api/v1/processing/backfill")).ReadAsync<BackfillPreviewResponse>();
        Assert.Equal((2, 3), (preview.EligibleCurrentVersions, preview.EligibleAllVersions));

        var first = await (await admin.PostAsJsonAsync("/api/v1/processing/backfill", new BackfillRequest(1, true))).ReadAsync<BackfillResponse>();
        Assert.Equal((1, 1), (first.Scheduled, first.RemainingEligible));
        var second = await (await admin.PostAsJsonAsync("/api/v1/processing/backfill", new BackfillRequest(10, true))).ReadAsync<BackfillResponse>();
        Assert.Equal((1, 0), (second.Scheduled, second.RemainingEligible));
        var third = await (await admin.PostAsJsonAsync("/api/v1/processing/backfill", new BackfillRequest(10, true))).ReadAsync<BackfillResponse>();
        Assert.Equal(0, third.Scheduled);
        var older = await (await admin.PostAsJsonAsync("/api/v1/processing/backfill", new BackfillRequest(10, false))).ReadAsync<BackfillResponse>();
        Assert.Equal((1, 0), (older.Scheduled, older.RemainingEligible));

        var jobs = await Factory.WithDbAsync(db => db.ProcessingJobs.ToListAsync());
        Assert.Equal(3, jobs.Count);
        Assert.Equal(3, jobs.Select(j => j.DocumentVersionId).Distinct().Count());
        Assert.All(jobs, j => Assert.Equal(ProcessingTrigger.Backfill, j.Trigger));
        Assert.DoesNotContain(jobs, j => j.DocumentId == archived.Id);
        Assert.Equal(4, await Factory.WithDbAsync(db => db.AuditLogs.CountAsync(l => l.Action == AuditActions.ProcessingBackfillScheduled)));

        using HttpResponseMessage invalid = await admin.PostAsJsonAsync("/api/v1/processing/backfill", new BackfillRequest(0, true));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }
}

/// <summary>Jobs survive an API restart: a new host with the worker enabled finishes what an earlier host queued.</summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class ProcessingRestartTests(PostgresServerFixture postgres) : IAsyncLifetime
{
    private readonly string storage = Path.Combine(Path.GetTempPath(), "spi-tests", "restart-" + Guid.NewGuid().ToString("N"));
    private string connection = string.Empty;

    public async Task InitializeAsync() => connection = await postgres.CreateDatabaseAsync();

    public Task DisposeAsync()
    {
        TestFolders.TryDelete(storage);
        return Task.CompletedTask;
    }

    private PortalApiFactory Host(bool worker) => new(connection, builder =>
    {
        builder.UseSetting("DocumentStorage:RootPath", storage);
        builder.UseSetting("DocumentProcessing:Enabled", worker ? "true" : "false");
        builder.UseSetting("DocumentProcessing:RetryDelaySeconds", "1");
    });

    [DockerFact]
    public async Task PendingAndInterruptedJobsAreProcessedAfterRestart()
    {
        Guid pendingVersion;
        Guid interruptedVersion;
        await using (PortalApiFactory first = Host(worker: false))
        {
            await first.MigrateAsync();
            using HttpClient admin = await first.AdminAsync();
            Guid category = (await (await admin.PostAsJsonAsync("/api/v1/categories", new CategoryRequest("Policies", null))).ReadAsync<CategoryResponse>()).Id;
            interruptedVersion = (await (await admin.PostAsync("/api/v1/documents", SampleFiles.Upload(RestartPdf(), "a.pdf", "application/pdf",
                ("Title", "Restart A"), ("CategoryId", category.ToString()), ("Classification", "Internal")))).ReadAsync<DocumentDetailsResponse>()).CurrentVersion!.Id;
            pendingVersion = (await (await admin.PostAsync("/api/v1/documents", SampleFiles.Upload(RestartPdf(), "b.pdf", "application/pdf",
                ("Title", "Restart B"), ("CategoryId", category.ToString()), ("Classification", "Internal")))).ReadAsync<DocumentDetailsResponse>()).CurrentVersion!.Id;

            // Simulate a crash while processing A: it is claimed (oldest job first), then the process is gone and the
            // lease expires. B is still pending.
            await using AsyncServiceScope scope = first.Services.CreateAsyncScope();
            ClaimedJob claimed = (await scope.ServiceProvider.GetRequiredService<IProcessingJobQueue>().ClaimNextAsync("crashing-worker", CancellationToken.None))!;
            Assert.Equal(interruptedVersion, await first.WithDbAsync(db => db.ProcessingJobs.Where(j => j.Id == claimed.JobId).Select(j => j.DocumentVersionId).SingleAsync()));
            await first.WithDbAsync(db => db.Database.ExecuteSqlRawAsync(
                "UPDATE \"DocumentProcessingJobs\" SET \"LeaseExpiresAtUtc\" = now() - interval '1 minute' WHERE \"Status\" = 'Processing'"));
        }

        await using PortalApiFactory second = Host(worker: true);
        _ = second.Server; // starting the host starts the worker
        DateTime deadline = DateTime.UtcNow.AddSeconds(45);
        List<DocumentProcessingJob> jobs = [];
        while (DateTime.UtcNow < deadline)
        {
            jobs = await second.WithDbAsync(db => db.ProcessingJobs.AsNoTracking().ToListAsync());
            if (jobs.Count == 2 && jobs.All(j => j.Status == ProcessingJobStatus.Completed))
            {
                break;
            }

            await Task.Delay(250);
        }

        Assert.All(jobs, j => Assert.Equal(ProcessingJobStatus.Completed, j.Status));
        Assert.Equal(2, await second.WithDbAsync(db => db.ProcessingResults.CountAsync(r => r.IsActive)));
        Assert.Equal(2, jobs.Single(j => j.DocumentVersionId == interruptedVersion).AttemptCount);
        Assert.Equal(1, jobs.Single(j => j.DocumentVersionId == pendingVersion).AttemptCount);
        Assert.Contains(await second.WithDbAsync(db => db.AuditLogs.Select(a => a.Action).ToListAsync()), a => a == AuditActions.ProcessingRecovered);
    }

    private static byte[] RestartPdf() => SecurityPolicy.Tests.Shared.TestDocuments.Pdf(
        [SecurityPolicy.Tests.Shared.TestDocuments.H1("Restart Policy"), SecurityPolicy.Tests.Shared.TestDocuments.Body("Jobs survive restarts.")]);
}
