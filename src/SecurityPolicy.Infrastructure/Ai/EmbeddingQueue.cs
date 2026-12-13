using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Ai;
using SecurityPolicy.Application.Audit;
using SecurityPolicy.Application.Indexing;
using SecurityPolicy.Domain.Ai;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Infrastructure.Persistence;

namespace SecurityPolicy.Infrastructure.Ai;

/// <summary>PostgreSQL embedding-job queue (same guarantees as the processing queue: atomic claims, lease-conditional writes).</summary>
internal sealed class EmbeddingJobQueue(
    ApplicationDbContext scoped,
    IDbContextFactory<ApplicationDbContext> factory,
    IOptions<AiOptions> options,
    TimeProvider clock) : IEmbeddingJobQueue
{
    private sealed record ClaimRow(Guid Id, int AttemptCount);

    private TimeSpan Lease => TimeSpan.FromSeconds(options.Value.Indexing.LeaseDurationSeconds);

    public async Task<ClaimedEmbeddingJob?> ClaimNextAsync(string workerIdentifier, CancellationToken cancellationToken)
    {
        await using ApplicationDbContext db = await factory.CreateDbContextAsync(cancellationToken);
        DateTimeOffset now = clock.GetUtcNow();
        DateTimeOffset lease = now + Lease;
        Guid token = Guid.NewGuid();
        string worker = workerIdentifier.Length <= EmbeddingJob.WorkerIdentifierMaxLength ? workerIdentifier : workerIdentifier[..EmbeddingJob.WorkerIdentifierMaxLength];
        string space = options.Value.Embedding.Space;
        List<ClaimRow> claimed = await db.Database.SqlQuery<ClaimRow>($"""
            UPDATE "EmbeddingJobs"
               SET "Status" = 'Running', "AttemptCount" = "AttemptCount" + 1, "StartedAtUtc" = COALESCE("StartedAtUtc", {now}),
                   "LeaseToken" = {token}, "LeaseExpiresAtUtc" = {lease}, "WorkerIdentifier" = {worker}, "UpdatedAtUtc" = {now}
             WHERE "Id" = (
                   SELECT "Id" FROM "EmbeddingJobs"
                    WHERE "Status" = 'Pending' AND "AvailableAtUtc" <= {now} AND "AttemptCount" < "MaximumAttempts"
                      AND "EmbeddingSpace" = {space}
                    ORDER BY "AvailableAtUtc", "CreatedAtUtc"
                    LIMIT 1
                    FOR UPDATE SKIP LOCKED)
            RETURNING "Id", "AttemptCount"
            """).ToListAsync(cancellationToken);
        return claimed.Count == 0 ? null : new ClaimedEmbeddingJob(claimed[0].Id, token, claimed[0].AttemptCount);
    }

    public async Task<bool> ReportProgressAsync(Guid jobId, Guid leaseToken, int embeddedCount, int reusedDelta, long tokensDelta,
        CancellationToken cancellationToken)
    {
        await using ApplicationDbContext db = await factory.CreateDbContextAsync(cancellationToken);
        DateTimeOffset now = clock.GetUtcNow();
        DateTimeOffset lease = now + Lease;
        int updated = await db.EmbeddingJobs
            .Where(j => j.Id == jobId && j.LeaseToken == leaseToken && j.Status == EmbeddingJobStatus.Running && j.LeaseExpiresAtUtc > now)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.EmbeddedCount, j => embeddedCount > j.ChunkCount ? j.ChunkCount : embeddedCount)
                .SetProperty(j => j.ReusedCount, j => j.ReusedCount + reusedDelta)
                .SetProperty(j => j.InputTokenCount, j => j.InputTokenCount + tokensDelta)
                .SetProperty(j => j.LeaseExpiresAtUtc, lease)
                .SetProperty(j => j.UpdatedAtUtc, now), cancellationToken);
        return updated == 1;
    }

    public async Task<bool> RenewLeaseAsync(Guid jobId, Guid leaseToken, CancellationToken cancellationToken)
    {
        await using ApplicationDbContext db = await factory.CreateDbContextAsync(cancellationToken);
        DateTimeOffset now = clock.GetUtcNow();
        DateTimeOffset lease = now + Lease;
        int updated = await db.EmbeddingJobs
            .Where(j => j.Id == jobId && j.LeaseToken == leaseToken && j.Status == EmbeddingJobStatus.Running && j.LeaseExpiresAtUtc > now)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.LeaseExpiresAtUtc, lease).SetProperty(j => j.UpdatedAtUtc, now), cancellationToken);
        return updated == 1;
    }

    public async Task<IReadOnlyList<RecoveredEmbeddingJob>> RecoverAbandonedAsync(CancellationToken cancellationToken)
    {
        await using ApplicationDbContext db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        DateTimeOffset now = clock.GetUtcNow();
        List<EmbeddingJob> expired = await db.EmbeddingJobs.FromSql($"""
            SELECT * FROM "EmbeddingJobs"
             WHERE "Status" = 'Running' AND "LeaseExpiresAtUtc" <= {now}
             ORDER BY "LeaseExpiresAtUtc"
             LIMIT 50
             FOR UPDATE SKIP LOCKED
            """).ToListAsync(cancellationToken);
        var recovered = new List<RecoveredEmbeddingJob>(expired.Count);
        foreach (EmbeddingJob job in expired)
        {
            // Treat the expired lease as an interrupted attempt (retryable while attempts remain).
            await db.EmbeddingJobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, j => j.AttemptCount < j.MaximumAttempts ? EmbeddingJobStatus.Pending : EmbeddingJobStatus.Failed)
                .SetProperty(j => j.FailureCode, EmbeddingFailureCode.Interrupted)
                .SetProperty(j => j.SafeFailureMessage, "Indexing was interrupted (the worker stopped or lost its lease).")
                .SetProperty(j => j.AvailableAtUtc, now + options.Value.Indexing.RetryDelayFor(job.AttemptCount))
                .SetProperty(j => j.CompletedAtUtc, j => j.AttemptCount < j.MaximumAttempts ? null : now)
                .SetProperty(j => j.LeaseToken, (Guid?)null)
                .SetProperty(j => j.LeaseExpiresAtUtc, (DateTimeOffset?)null)
                .SetProperty(j => j.WorkerIdentifier, (string?)null)
                .SetProperty(j => j.UpdatedAtUtc, now), cancellationToken);
            recovered.Add(new RecoveredEmbeddingJob(job.Id, job.DocumentId,
                job.AttemptCount < job.MaximumAttempts ? EmbeddingJobStatus.Pending : EmbeddingJobStatus.Failed));
        }

        await transaction.CommitAsync(cancellationToken);
        return recovered;
    }

    public async Task ReleaseAsync(Guid jobId, Guid leaseToken, CancellationToken cancellationToken)
    {
        await using ApplicationDbContext db = await factory.CreateDbContextAsync(cancellationToken);
        DateTimeOffset now = clock.GetUtcNow();
        await db.EmbeddingJobs.Where(j => j.Id == jobId && j.LeaseToken == leaseToken && j.Status == EmbeddingJobStatus.Running)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, EmbeddingJobStatus.Pending)
                .SetProperty(j => j.AttemptCount, j => j.AttemptCount > 0 ? j.AttemptCount - 1 : 0)
                .SetProperty(j => j.AvailableAtUtc, now)
                .SetProperty(j => j.LeaseToken, (Guid?)null)
                .SetProperty(j => j.LeaseExpiresAtUtc, (DateTimeOffset?)null)
                .SetProperty(j => j.WorkerIdentifier, (string?)null)
                .SetProperty(j => j.UpdatedAtUtc, now), cancellationToken);
    }

    public async Task<EmbeddingJob?> LockForUpdateAsync(Guid jobId, CancellationToken cancellationToken)
    {
        if (scoped.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Locking an embedding job requires an active transaction.");
        }

        foreach (var entry in scoped.ChangeTracker.Entries<EmbeddingJob>().Where(e => e.Entity.Id == jobId).ToList())
        {
            entry.State = EntityState.Detached;
        }

        List<EmbeddingJob> rows = await scoped.EmbeddingJobs.FromSql($"""SELECT * FROM "EmbeddingJobs" WHERE "Id" = {jobId} FOR UPDATE""")
            .ToListAsync(cancellationToken);
        return rows.SingleOrDefault();
    }
}

internal sealed class EmbeddingSignal : IEmbeddingSignal, IDisposable
{
    private readonly SemaphoreSlim semaphore = new(0, 1);

    public void Notify()
    {
        try
        {
            semaphore.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    public async Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) => await semaphore.WaitAsync(timeout, cancellationToken);

    public void Dispose() => semaphore.Dispose();
}

/// <summary>
/// Background embedding indexer. Polls the durable queue (or wakes on a signal), recovers expired leases, runs up to
/// MaximumConcurrentJobs jobs with a lease heartbeat, and hands jobs back on graceful shutdown. Pending jobs survive
/// restarts and stay queued while AI or the worker is disabled.
/// </summary>
internal sealed class EmbeddingIndexingWorker(
    IServiceScopeFactory scopes,
    IEmbeddingSignal signal,
    IOptions<AiOptions> options,
    TimeProvider clock,
    ILogger<EmbeddingIndexingWorker> logger) : BackgroundService
{
    private static readonly AuditActor System = new(null, "system");
    private readonly string workerIdentifier = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid().ToString("N")[..8]}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        AiOptions settings = options.Value;
        if (!settings.Enabled || !settings.Indexing.WorkerEnabled)
        {
            logger.LogInformation("Embedding indexing worker is disabled; pending indexing jobs stay queued.");
            return;
        }

        int concurrency = settings.Indexing.MaximumConcurrentJobs;
        using var slots = new SemaphoreSlim(concurrency, concurrency);
        var running = new List<Task>();
        DateTimeOffset nextRecovery = DateTimeOffset.MinValue;
        int failures = 0;
        logger.LogInformation("Embedding indexing worker {WorkerIdentifier} started for space {EmbeddingSpace}.", workerIdentifier, settings.Embedding.Space);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (clock.GetUtcNow() >= nextRecovery)
                {
                    await RecoverAsync(stoppingToken);
                    nextRecovery = clock.GetUtcNow() + TimeSpan.FromSeconds(Math.Clamp(settings.Indexing.LeaseDurationSeconds / 2, 5, 60));
                }

                while (await slots.WaitAsync(0, stoppingToken))
                {
                    ClaimedEmbeddingJob? job;
                    try
                    {
                        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                        job = await scope.ServiceProvider.GetRequiredService<IEmbeddingJobQueue>().ClaimNextAsync(workerIdentifier, stoppingToken);
                    }
                    catch
                    {
                        slots.Release();
                        throw;
                    }

                    if (job is null)
                    {
                        slots.Release();
                        break;
                    }

                    running.Add(RunAsync(job, slots, stoppingToken));
                }

                running.RemoveAll(t => t.IsCompleted);
                failures = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                failures++;
                TimeSpan delay = TimeSpan.FromSeconds(Math.Min(60, settings.Indexing.PollIntervalSeconds * Math.Pow(2, Math.Min(failures, 6))));
                logger.LogWarning("Embedding indexing poll failed ({ExceptionType}); retrying in {DelaySeconds}s.", exception.GetType().Name, (int)delay.TotalSeconds);
                try
                {
                    await Task.Delay(delay, clock, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                continue;
            }

            try
            {
                await signal.WaitAsync(TimeSpan.FromSeconds(settings.Indexing.PollIntervalSeconds), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        await Task.WhenAll(running);
    }

    private async Task RunAsync(ClaimedEmbeddingJob job, SemaphoreSlim slots, CancellationToken stoppingToken)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        bool leaseLost = false;
        Task heartbeat = Task.Run(async () =>
        {
            TimeSpan interval = TimeSpan.FromSeconds(Math.Max(5, options.Value.Indexing.LeaseDurationSeconds / 3));
            try
            {
                while (true)
                {
                    await Task.Delay(interval, clock, cancellation.Token);
                    await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                    if (!await scope.ServiceProvider.GetRequiredService<IEmbeddingJobQueue>().RenewLeaseAsync(job.JobId, job.LeaseToken, cancellation.Token))
                    {
                        // Expired or cancelled by an administrator: stop working on it.
                        leaseLost = true;
                        await cancellation.CancelAsync();
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                logger.LogWarning("Lease renewal for embedding job {EmbeddingJobId} failed ({ExceptionType}).", job.JobId, exception.GetType().Name);
            }
        }, CancellationToken.None);

        IndexingOutcome? outcome = null;
        Guid documentId = Guid.Empty;
        try
        {
            await using AsyncServiceScope scope = scopes.CreateAsyncScope();
            outcome = await scope.ServiceProvider.GetRequiredService<IEmbeddingIndexer>().RunAsync(job, cancellation.Token);
            documentId = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().EmbeddingJobs.Where(j => j.Id == job.JobId)
                .Select(j => j.DocumentId).SingleOrDefaultAsync(CancellationToken.None);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!leaseLost && stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await scope.ServiceProvider.GetRequiredService<IEmbeddingJobQueue>().ReleaseAsync(job.JobId, job.LeaseToken, timeout.Token);
                }
                catch (Exception exception)
                {
                    logger.LogWarning("Embedding job {EmbeddingJobId} could not be released ({ExceptionType}); lease expiry will recover it.",
                        job.JobId, exception.GetType().Name);
                }
            }
        }
        catch (Exception exception)
        {
            logger.LogError("Embedding job {EmbeddingJobId} crashed ({ExceptionType}); lease expiry will recover it.", job.JobId, exception.GetType().Name);
        }
        finally
        {
            await cancellation.CancelAsync();
            await heartbeat;
            slots.Release();
            signal.Notify();
        }

        if (outcome is IndexingOutcome.Completed or IndexingOutcome.Failed)
        {
            await using AsyncServiceScope scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IAuditService>().RecordAsync(
                outcome == IndexingOutcome.Completed ? AuditActions.IndexingCompleted : AuditActions.IndexingFailed,
                outcome == IndexingOutcome.Completed ? AuditOutcome.Success : AuditOutcome.Failure, "Document", documentId.ToString(),
                new Dictionary<string, string?> { ["jobId"] = job.JobId.ToString(), ["attempt"] = job.AttemptCount.ToString(CultureInfo.InvariantCulture) },
                System, CancellationToken.None);
            if (outcome == IndexingOutcome.Failed)
            {
                await scope.ServiceProvider.GetRequiredService<Application.Notifications.INotificationPublisher>()
                    .PublishAdministratorsAsync(Domain.Notifications.NotificationType.IndexingFailed, documentId, CancellationToken.None);
            }
        }
    }

    private async Task RecoverAsync(CancellationToken stoppingToken)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        IReadOnlyList<RecoveredEmbeddingJob> recovered = await scope.ServiceProvider.GetRequiredService<IEmbeddingJobQueue>().RecoverAbandonedAsync(stoppingToken);
        foreach (RecoveredEmbeddingJob job in recovered)
        {
            logger.LogWarning("Embedding job {EmbeddingJobId} had an expired lease and was recovered as {Status}.", job.JobId, job.NewStatus);
            await scope.ServiceProvider.GetRequiredService<IAuditService>().RecordAsync(AuditActions.IndexingRecovered, AuditOutcome.Failure, "Document",
                job.DocumentId.ToString(), new Dictionary<string, string?> { ["jobId"] = job.JobId.ToString(), ["newStatus"] = job.NewStatus.ToString() },
                System, stoppingToken);
        }

        if (recovered.Count > 0)
        {
            signal.Notify();
        }
    }
}

/// <summary>Deletes conversations inactive for longer than Ai:Assistant:ConversationRetentionDays (checked hourly).</summary>
internal sealed class ConversationRetentionWorker(
    IServiceScopeFactory scopes,
    IOptions<AiOptions> options,
    TimeProvider clock,
    ILogger<ConversationRetentionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                ApplicationDbContext db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                DateTimeOffset cutoff = clock.GetUtcNow() - TimeSpan.FromDays(options.Value.Assistant.ConversationRetentionDays);
                int deleted = await db.Conversations.Where(c => c.LastActivityAtUtc < cutoff).ExecuteDeleteAsync(stoppingToken);
                if (deleted > 0)
                {
                    logger.LogInformation("Conversation retention removed {Count} conversation(s) inactive since before {Cutoff:O}.", deleted, cutoff);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning("Conversation retention run failed ({ExceptionType}).", exception.GetType().Name);
            }

            try
            {
                await Task.Delay(TimeSpan.FromHours(1), clock, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
