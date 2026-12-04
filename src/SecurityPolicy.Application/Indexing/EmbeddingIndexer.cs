using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Ai;
using SecurityPolicy.Application.Processing;
using SecurityPolicy.Domain.Ai;
using SecurityPolicy.Domain.Processing;

namespace SecurityPolicy.Application.Indexing;

public sealed record ClaimedEmbeddingJob(Guid JobId, Guid LeaseToken, int AttemptCount);

public sealed record RecoveredEmbeddingJob(Guid JobId, Guid DocumentId, EmbeddingJobStatus NewStatus);

/// <summary>PostgreSQL-backed queue for embedding jobs (atomic SKIP LOCKED claims, lease-conditional updates).</summary>
public interface IEmbeddingJobQueue
{
    Task<ClaimedEmbeddingJob?> ClaimNextAsync(string workerIdentifier, CancellationToken cancellationToken);

    /// <summary>Extends the lease and records progress; false when the lease is gone (expired, cancelled) — stop.</summary>
    Task<bool> ReportProgressAsync(Guid jobId, Guid leaseToken, int embeddedCount, int reusedDelta, long tokensDelta, CancellationToken cancellationToken);

    Task<bool> RenewLeaseAsync(Guid jobId, Guid leaseToken, CancellationToken cancellationToken);

    Task<IReadOnlyList<RecoveredEmbeddingJob>> RecoverAbandonedAsync(CancellationToken cancellationToken);

    Task ReleaseAsync(Guid jobId, Guid leaseToken, CancellationToken cancellationToken);

    /// <summary>Loads the job tracked and row-locked inside the caller's transaction.</summary>
    Task<EmbeddingJob?> LockForUpdateAsync(Guid jobId, CancellationToken cancellationToken);
}

public interface IEmbeddingSignal
{
    void Notify();

    Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken);
}

public enum IndexingOutcome
{
    Completed,
    RetryScheduled,
    Failed,
    LeaseLost
}

public interface IEmbeddingIndexer
{
    Task<IndexingOutcome> RunAsync(ClaimedEmbeddingJob job, CancellationToken cancellationToken);
}

/// <summary>Creates embedding jobs consistently (publication hook, administrator requests, batches).</summary>
public static class EmbeddingJobs
{
    public static EmbeddingJob Create(Guid documentId, Guid versionId, Guid resultId, int generation, int chunkCount, string space,
        EmbeddingJobTrigger trigger, IndexingOptions options, Guid? requestedBy, DateTimeOffset now) =>
        new(documentId, versionId, resultId, generation, space, trigger, options.MaximumAttempts, chunkCount, requestedBy, now);

    /// <summary>
    /// Hash of the document facts that enter every chunk's embedding context. A different fingerprint than the one a
    /// completed job recorded means the vectors were built with stale context (renamed, recategorised…).
    /// </summary>
    public static string Fingerprint(string title, string? category, int versionNumber, string? declaredIdentifier, string? declaredVersion,
        string? detectedTitle) =>
        EmbeddingInput.Hash(string.Join((char)0x1F, title, category ?? string.Empty, versionNumber.ToString(CultureInfo.InvariantCulture),
            declaredIdentifier ?? string.Empty, declaredVersion ?? string.Empty, detectedTitle ?? string.Empty));

    public static EmbeddingFailureCode Map(AiFailureKind kind) => kind switch
    {
        AiFailureKind.RateLimited => EmbeddingFailureCode.ProviderRateLimited,
        AiFailureKind.Timeout => EmbeddingFailureCode.ProviderTimeout,
        AiFailureKind.Rejected => EmbeddingFailureCode.ProviderRejected,
        AiFailureKind.InvalidResponse => EmbeddingFailureCode.InvalidResponse,
        AiFailureKind.DimensionMismatch => EmbeddingFailureCode.DimensionMismatch,
        AiFailureKind.InputTooLong or AiFailureKind.ContextOverflow => EmbeddingFailureCode.InputTooLong,
        AiFailureKind.Disabled => EmbeddingFailureCode.Disabled,
        _ => EmbeddingFailureCode.ProviderUnavailable
    };
}

/// <summary>
/// Executes one embedding job. Resumable and idempotent: chunks that already have a vector whose input hash equals
/// the current input are skipped; vectors built from a different input (stale context) are replaced; identical
/// inputs anywhere in the same space are copied instead of re-embedded. Only chunk text and the derived context
/// header are sent to the embedding provider, and only to the configured (local) provider.
/// </summary>
internal sealed class EmbeddingIndexer(
    IApplicationDbContext db,
    IEmbeddingJobQueue queue,
    IEmbeddingProvider provider,
    IOptions<AiOptions> options,
    TimeProvider clock,
    ILogger<EmbeddingIndexer> logger) : IEmbeddingIndexer
{
    private sealed record PendingInput(DocumentChunk Chunk, string Input, string ContextHash, string InputHash);

    public async Task<IndexingOutcome> RunAsync(ClaimedEmbeddingJob job, CancellationToken cancellationToken)
    {
        EmbeddingJob? info = await db.EmbeddingJobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == job.JobId, cancellationToken);
        if (info is null)
        {
            return IndexingOutcome.LeaseLost;
        }

        EmbeddingModelInfo model = provider.Model;
        if (!options.Value.Enabled)
        {
            return await FailAsync(job, EmbeddingFailureCode.Disabled, "AI features are disabled; the job was not run.");
        }

        if (!string.Equals(info.EmbeddingSpace, model.Space, StringComparison.Ordinal))
        {
            return await FailAsync(job, EmbeddingFailureCode.ProviderRejected,
                "The job targets a different embedding model than the one configured. Schedule a new indexing job.");
        }

        var source = await (from r in db.ProcessingResults.AsNoTracking()
                            join v in db.DocumentVersions.AsNoTracking() on r.DocumentVersionId equals v.Id
                            join d in db.Documents.AsNoTracking() on r.DocumentId equals d.Id
                            where r.Id == info.ResultId
                            select new { Result = r, v.VersionNumber, d.Title, Category = d.Category!.Name }).SingleOrDefaultAsync(cancellationToken);
        if (source is null)
        {
            return await FailAsync(job, EmbeddingFailureCode.SourceUnavailable, "The processing result no longer exists.");
        }

        DocumentProcessingResult result = source.Result;
        var context = new EmbeddingContext(source.Title, source.Category, source.VersionNumber, result.DeclaredIdentifier, result.DeclaredVersion);
        string fingerprint = EmbeddingJobs.Fingerprint(source.Title, source.Category, source.VersionNumber, result.DeclaredIdentifier,
            result.DeclaredVersion, result.DetectedTitle);

        try
        {
            List<DocumentChunk> chunks = await db.DocumentChunks.AsNoTracking().Where(c => c.ResultId == result.Id)
                .OrderBy(c => c.ChunkIndex).ToListAsync(cancellationToken);
            Dictionary<Guid, string> existing = await db.ChunkEmbeddings.AsNoTracking()
                .Where(e => e.ResultId == result.Id && e.EmbeddingSpace == model.Space)
                .ToDictionaryAsync(e => e.ChunkId, e => e.InputHash, cancellationToken);

            var pending = new List<PendingInput>();
            var stale = new List<Guid>();
            foreach (DocumentChunk chunk in chunks)
            {
                string header = EmbeddingInput.Header(context, chunk.HeadingPath, chunk.Structure, result.DetectedTitle);
                string input = header + EmbeddingInput.HeaderSeparator + chunk.Text;
                string inputHash = EmbeddingInput.Hash(input);
                if (existing.TryGetValue(chunk.Id, out string? storedHash))
                {
                    if (storedHash == inputHash)
                    {
                        continue;
                    }

                    stale.Add(chunk.Id);
                }

                if (TokenBudget.SentencePieceUpperBound(input) > model.MaximumInputTokens)
                {
                    // Never truncated silently: a chunk that could exceed the model limit fails the job visibly.
                    return await FailAsync(job, EmbeddingFailureCode.InputTooLong, string.Create(CultureInfo.InvariantCulture,
                        $"Chunk {chunk.ChunkIndex} may exceed the embedding model's {model.MaximumInputTokens}-token input limit; it was not truncated."));
                }

                pending.Add(new PendingInput(chunk, input, EmbeddingInput.Hash(header), inputHash));
            }

            if (stale.Count > 0)
            {
                // Vectors built from outdated context are derived data: replace them (the chunk text itself is never changed).
                await db.ChunkEmbeddings.Where(e => e.EmbeddingSpace == model.Space && stale.Contains(e.ChunkId)).ExecuteDeleteAsync(cancellationToken);
            }

            int done = chunks.Count - pending.Count;
            int batchSize = options.Value.Embedding.BatchSize;
            for (int offset = 0; offset < pending.Count; offset += batchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                List<PendingInput> batch = pending.Skip(offset).Take(batchSize).ToList();
                (int reused, long tokens) = await EmbedBatchAsync(batch, info, model, cancellationToken);
                done += batch.Count;
                if (!await queue.ReportProgressAsync(job.JobId, job.LeaseToken, done, reused, tokens, cancellationToken))
                {
                    logger.LogInformation("Embedding job {EmbeddingJobId} stopped: lease lost or job cancelled.", job.JobId);
                    return IndexingOutcome.LeaseLost;
                }
            }

            return await CompleteAsync(job, chunks.Count, fingerprint);
        }
        catch (AiProviderException exception)
        {
            return await FailAsync(job, EmbeddingJobs.Map(exception.Kind), exception.Message);
        }
        catch (DbUpdateException exception) when (db.IsUniqueViolation(exception))
        {
            // Another worker wrote the same vectors (should not happen with one active job per result); retry resumes.
            return await FailAsync(job, EmbeddingFailureCode.DatabaseFailure, "Concurrent indexing was detected; the job will resume.");
        }
        catch (Exception exception) when (exception is DbUpdateException or System.Data.Common.DbException or TimeoutException)
        {
            logger.LogWarning("Embedding job {EmbeddingJobId} hit a database error ({ExceptionType}).", job.JobId, exception.GetType().Name);
            return await FailAsync(job, EmbeddingFailureCode.DatabaseFailure, "A database error interrupted indexing; it will be retried.");
        }
    }

    private async Task<(int Reused, long Tokens)> EmbedBatchAsync(List<PendingInput> batch, EmbeddingJob info, EmbeddingModelInfo model,
        CancellationToken cancellationToken)
    {
        string[] hashes = batch.Select(b => b.InputHash).Distinct().ToArray();
        Dictionary<string, float[]> reusable = (await db.ChunkEmbeddings.AsNoTracking()
                .Where(e => e.EmbeddingSpace == model.Space && hashes.Contains(e.InputHash))
                .Select(e => new { e.InputHash, e.Vector }).ToListAsync(cancellationToken))
            .GroupBy(e => e.InputHash).ToDictionary(g => g.Key, g => g.First().Vector);

        List<PendingInput> toEmbed = batch.Where(b => !reusable.ContainsKey(b.InputHash)).ToList();
        long tokens = 0;
        var computed = new Dictionary<string, float[]>(StringComparer.Ordinal);
        if (toEmbed.Count > 0)
        {
            EmbeddingBatch vectors = await provider.EmbedAsync(toEmbed.Select(b => b.Input).ToList(), EmbeddingPurpose.Document, cancellationToken);
            if (vectors.Vectors.Count != toEmbed.Count || vectors.Vectors.Any(v => v.Length != model.Dimensions))
            {
                throw new AiProviderException(AiFailureKind.DimensionMismatch, "The embedding provider returned vectors of an unexpected count or size.");
            }

            tokens = vectors.InputTokens ?? 0;
            for (int i = 0; i < toEmbed.Count; i++)
            {
                computed[toEmbed[i].InputHash] = vectors.Vectors[i];
            }
        }

        DateTimeOffset now = clock.GetUtcNow();
        int? perInputTokens = toEmbed.Count == 1 && tokens > 0 ? (int)tokens : null;
        foreach (PendingInput item in batch)
        {
            float[] vector = reusable.TryGetValue(item.InputHash, out float[]? copy) ? copy : computed[item.InputHash];
            db.ChunkEmbeddings.Add(new ChunkEmbedding(item.Chunk.Id, item.Chunk.ResultId, item.Chunk.DocumentId, item.Chunk.DocumentVersionId,
                item.Chunk.Generation, model.Space, vector, item.Chunk.ContentHash, item.ContextHash, item.InputHash,
                reusable.ContainsKey(item.InputHash) ? null : perInputTokens, info.Id, now));
        }

        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();
        return (batch.Count - toEmbed.Count, tokens);
    }

    private async Task<IndexingOutcome> CompleteAsync(ClaimedEmbeddingJob job, int chunkCount, string fingerprint)
    {
        CancellationToken none = CancellationToken.None;
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(none);
        EmbeddingJob? tracked = await queue.LockForUpdateAsync(job.JobId, none);
        DateTimeOffset now = clock.GetUtcNow();
        if (tracked is null || !tracked.HoldsLease(job.LeaseToken, now))
        {
            await transaction.RollbackAsync(none);
            return IndexingOutcome.LeaseLost;
        }

        int embedded = await db.ChunkEmbeddings.CountAsync(e => e.ResultId == tracked.ResultId && e.EmbeddingSpace == tracked.EmbeddingSpace, none);
        if (embedded != chunkCount || tracked.ChunkCount != chunkCount)
        {
            await transaction.RollbackAsync(none);
            return await FailAsync(job, EmbeddingFailureCode.UnexpectedFailure, "The number of stored vectors does not match the chunk count; the job will be retried.");
        }

        tracked.Complete(embedded, fingerprint, job.LeaseToken, now);
        await db.SaveChangesAsync(none);
        await transaction.CommitAsync(none);
        return IndexingOutcome.Completed;
    }

    private async Task<IndexingOutcome> FailAsync(ClaimedEmbeddingJob job, EmbeddingFailureCode code, string safeMessage)
    {
        CancellationToken none = CancellationToken.None;
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(none);
        EmbeddingJob? tracked = await queue.LockForUpdateAsync(job.JobId, none);
        DateTimeOffset now = clock.GetUtcNow();
        if (tracked is null || !tracked.HoldsLease(job.LeaseToken, now))
        {
            await transaction.RollbackAsync(none);
            return IndexingOutcome.LeaseLost;
        }

        // Exponential back-off with jitter (bounded attempts; never an infinite loop).
        TimeSpan delay = options.Value.Indexing.RetryDelayFor(tracked.AttemptCount);
        delay += TimeSpan.FromMilliseconds(delay.TotalMilliseconds * 0.2 * Random.Shared.NextDouble());
        tracked.Fail(code, safeMessage, now + delay, job.LeaseToken, now);
        await db.SaveChangesAsync(none);
        await transaction.CommitAsync(none);
        logger.LogWarning("Embedding job {EmbeddingJobId} failed with {FailureCode}; new status {Status}.", job.JobId, code, tracked.Status);
        return tracked.Status == EmbeddingJobStatus.Pending ? IndexingOutcome.RetryScheduled : IndexingOutcome.Failed;
    }
}
