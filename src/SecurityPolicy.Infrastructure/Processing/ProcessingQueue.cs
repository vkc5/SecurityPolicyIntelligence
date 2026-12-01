using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Processing;
using SecurityPolicy.Domain.Processing;
using SecurityPolicy.Infrastructure.Persistence;

namespace SecurityPolicy.Infrastructure.Processing;

/// <summary>
/// PostgreSQL implementation of the durable job queue. Claims and lease updates run in their own short-lived
/// contexts (single statements, no transaction held during extraction); only <see cref="LockForUpdateAsync"/> uses
/// the caller's scoped context so it can participate in the caller's publish/cancel transaction.
/// </summary>
internal sealed class ProcessingJobQueue(
    ApplicationDbContext scoped,
    IDbContextFactory<ApplicationDbContext> factory,
    IOptions<DocumentProcessingOptions> options,
    TimeProvider clock) : IProcessingJobQueue
{
    private const int RecoveryBatchSize = 50;

    private sealed record ClaimRow(Guid Id, int AttemptCount);

    public async Task<ClaimedJob?> ClaimNextAsync(string workerIdentifier, CancellationToken cancellationToken)
    {
        await using ApplicationDbContext db = await factory.CreateDbContextAsync(cancellationToken);
        DateTimeOffset now = clock.GetUtcNow();
        DateTimeOffset lease = now + options.Value.LeaseDuration;
        Guid token = Guid.NewGuid();
        string worker = workerIdentifier.Length <= DocumentProcessingJob.WorkerIdentifierMaxLength
            ? workerIdentifier : workerIdentifier[..DocumentProcessingJob.WorkerIdentifierMaxLength];

        // One atomic statement: the sub-select locks one eligible row and skips rows other workers hold.
        List<ClaimRow> claimed = await db.Database.SqlQuery<ClaimRow>($"""
            UPDATE "DocumentProcessingJobs"
               SET "Status" = 'Processing', "Stage" = 'Validating', "AttemptCount" = "AttemptCount" + 1,
                   "StartedAtUtc" = COALESCE("StartedAtUtc", {now}), "LastAttemptAtUtc" = {now},
                   "LeaseToken" = {token}, "LeaseExpiresAtUtc" = {lease}, "WorkerIdentifier" = {worker}, "UpdatedAtUtc" = {now}
             WHERE "Id" = (
                   SELECT "Id" FROM "DocumentProcessingJobs"
                    WHERE "Status" = 'Pending' AND "AvailableAtUtc" <= {now} AND "AttemptCount" < "MaximumAttempts"
                    ORDER BY "AvailableAtUtc", "CreatedAtUtc"
                    LIMIT 1
                    FOR UPDATE SKIP LOCKED)
            RETURNING "Id", "AttemptCount"
            """).ToListAsync(cancellationToken);
        return claimed.Count == 0 ? null : new ClaimedJob(claimed[0].Id, token, claimed[0].AttemptCount);
    }

    public async Task<bool> RenewLeaseAsync(Guid jobId, Guid leaseToken, CancellationToken cancellationToken)
    {
        await using ApplicationDbContext db = await factory.CreateDbContextAsync(cancellationToken);
        DateTimeOffset now = clock.GetUtcNow();
        DateTimeOffset lease = now + options.Value.LeaseDuration;
        int updated = await db.ProcessingJobs
            .Where(j => j.Id == jobId && j.LeaseToken == leaseToken && j.Status == ProcessingJobStatus.Processing && j.LeaseExpiresAtUtc > now)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.LeaseExpiresAtUtc, lease).SetProperty(j => j.UpdatedAtUtc, now), cancellationToken);
        return updated == 1;
    }

    public async Task<bool> SetStageAsync(Guid jobId, Guid leaseToken, ProcessingStage stage, CancellationToken cancellationToken)
    {
        await using ApplicationDbContext db = await factory.CreateDbContextAsync(cancellationToken);
        DateTimeOffset now = clock.GetUtcNow();
        int updated = await db.ProcessingJobs
            .Where(j => j.Id == jobId && j.LeaseToken == leaseToken && j.Status == ProcessingJobStatus.Processing && j.LeaseExpiresAtUtc > now)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Stage, stage).SetProperty(j => j.UpdatedAtUtc, now), cancellationToken);
        return updated == 1;
    }

    public async Task<IReadOnlyList<RecoveredJob>> RecoverAbandonedAsync(CancellationToken cancellationToken)
    {
        await using ApplicationDbContext db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        DateTimeOffset now = clock.GetUtcNow();
        // Rows a live worker is publishing are locked and skipped; their lease check happens under that lock.
        List<DocumentProcessingJob> expired = await db.ProcessingJobs.FromSql($"""
            SELECT * FROM "DocumentProcessingJobs"
             WHERE "Status" = 'Processing' AND "LeaseExpiresAtUtc" <= {now}
             ORDER BY "LeaseExpiresAtUtc"
             LIMIT {RecoveryBatchSize}
             FOR UPDATE SKIP LOCKED
            """).ToListAsync(cancellationToken);
        var recovered = new List<RecoveredJob>(expired.Count);
        foreach (DocumentProcessingJob job in expired)
        {
            job.RecoverAbandoned(now + options.Value.RetryDelayFor(job.AttemptCount), now);
            recovered.Add(new RecoveredJob(job.Id, job.DocumentId, job.DocumentVersionId, job.Status));
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return recovered;
    }

    public async Task ReleaseAsync(Guid jobId, Guid leaseToken, CancellationToken cancellationToken)
    {
        await using ApplicationDbContext db = await factory.CreateDbContextAsync(cancellationToken);
        DateTimeOffset now = clock.GetUtcNow();
        await db.ProcessingJobs
            .Where(j => j.Id == jobId && j.LeaseToken == leaseToken && j.Status == ProcessingJobStatus.Processing)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, ProcessingJobStatus.Pending)
                .SetProperty(j => j.Stage, ProcessingStage.Waiting)
                .SetProperty(j => j.AttemptCount, j => j.AttemptCount > 0 ? j.AttemptCount - 1 : 0)
                .SetProperty(j => j.AvailableAtUtc, now)
                .SetProperty(j => j.LeaseToken, (Guid?)null)
                .SetProperty(j => j.LeaseExpiresAtUtc, (DateTimeOffset?)null)
                .SetProperty(j => j.WorkerIdentifier, (string?)null)
                .SetProperty(j => j.UpdatedAtUtc, now), cancellationToken);
    }

    public async Task<DocumentProcessingJob?> LockForUpdateAsync(Guid jobId, CancellationToken cancellationToken)
    {
        if (scoped.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Locking a processing job requires an active transaction.");
        }

        // Always read the locked row's current values, never a stale tracked copy.
        foreach (var entry in scoped.ChangeTracker.Entries<DocumentProcessingJob>().Where(e => e.Entity.Id == jobId).ToList())
        {
            entry.State = EntityState.Detached;
        }

        List<DocumentProcessingJob> rows = await scoped.ProcessingJobs
            .FromSql($"""SELECT * FROM "DocumentProcessingJobs" WHERE "Id" = {jobId} FOR UPDATE""")
            .ToListAsync(cancellationToken);
        return rows.SingleOrDefault();
    }
}

/// <summary>Coalescing wake-up signal (at most one pending notification).</summary>
internal sealed class ProcessingSignal : IProcessingSignal, IDisposable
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
            // Already signalled.
        }
    }

    public async Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        await semaphore.WaitAsync(timeout, cancellationToken);

    public void Dispose() => semaphore.Dispose();
}
