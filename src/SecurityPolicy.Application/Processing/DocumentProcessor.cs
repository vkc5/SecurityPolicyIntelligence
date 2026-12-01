using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Audit;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Processing;

namespace SecurityPolicy.Application.Processing;

public enum ProcessingOutcome
{
    Completed,
    RequiresOcr,
    RetryScheduled,
    Failed,
    LeaseLost
}

/// <summary>Runs one claimed job through the pipeline. Called by the background worker inside its own DI scope.</summary>
public interface IDocumentProcessor
{
    /// <summary>
    /// Throws <see cref="OperationCanceledException"/> only when <paramref name="cancellationToken"/> is cancelled
    /// (shutdown or lost lease); the worker then releases the job or leaves it to lease recovery.
    /// </summary>
    Task<ProcessingOutcome> ProcessAsync(ClaimedJob job, CancellationToken cancellationToken);
}

internal sealed class DocumentProcessor(
    IApplicationDbContext db,
    IProcessingJobQueue queue,
    IDocumentStorage storage,
    IEnumerable<IDocumentTextExtractor> extractors,
    IAuditService audit,
    IOptions<DocumentProcessingOptions> options,
    TimeProvider clock,
    ILogger<DocumentProcessor> logger) : IDocumentProcessor
{
    private static readonly AuditActor System = new(null, "system");
    private static readonly TimeSpan TimeoutGrace = TimeSpan.FromSeconds(5);

    private sealed class LeaseLostException() : Exception("The processing lease was lost.");

    private sealed record JobInfo(Guid DocumentId, Guid DocumentVersionId, int Generation, string PipelineVersion, int AttemptCount, int MaximumAttempts);

    public async Task<ProcessingOutcome> ProcessAsync(ClaimedJob job, CancellationToken cancellationToken)
    {
        DocumentProcessingOptions settings = options.Value;
        JobInfo? info = await db.ProcessingJobs.AsNoTracking().Where(j => j.Id == job.JobId)
            .Select(j => new JobInfo(j.DocumentId, j.DocumentVersionId, j.Generation, j.PipelineVersion, j.AttemptCount, j.MaximumAttempts))
            .SingleOrDefaultAsync(cancellationToken);
        if (info is null)
        {
            return ProcessingOutcome.LeaseLost;
        }

        using IDisposable? scope = logger.BeginScope(new Dictionary<string, object>
        {
            ["ProcessingJobId"] = job.JobId,
            ["DocumentVersionId"] = info.DocumentVersionId
        });
        await AuditAsync(AuditActions.ProcessingStarted, AuditOutcome.Success, info, job.JobId, new()
        {
            ["attempt"] = info.AttemptCount.ToString(CultureInfo.InvariantCulture),
            ["maximumAttempts"] = info.MaximumAttempts.ToString(CultureInfo.InvariantCulture)
        });

        try
        {
            var version = await db.DocumentVersions.AsNoTracking().Where(v => v.Id == info.DocumentVersionId)
                .Select(v => new { v.StoredFileIdentifier, v.Sha256, v.ContentType, v.FileSizeBytes })
                .SingleOrDefaultAsync(cancellationToken)
                ?? throw new DocumentExtractionException(ProcessingFailureCode.FileNotFound, "The document version no longer exists.");

            byte[] content = await ReadVerifiedAsync(version.StoredFileIdentifier, version.Sha256, version.FileSizeBytes, settings, cancellationToken);
            IDocumentTextExtractor extractor = extractors.FirstOrDefault(e => e.CanExtract(version.ContentType))
                ?? throw new DocumentExtractionException(ProcessingFailureCode.UnsupportedFormat, "No text extractor supports this file type.");

            await StageAsync(job, ProcessingStage.Extracting, cancellationToken);
            RawExtraction raw = await ExtractAsync(extractor, content, settings, cancellationToken);

            await StageAsync(job, ProcessingStage.Normalizing, cancellationToken);
            NormalizedContent normalized = ContentAssembler.Assemble(raw.Blocks, settings.ExtractionLimits);
            if (normalized.Blocks.Count == 0)
            {
                bool ocr = raw.PageCount is not null || raw.HasImagesWithoutText;
                throw new DocumentExtractionException(
                    ocr ? ProcessingFailureCode.RequiresOcr : ProcessingFailureCode.NoExtractableText,
                    ocr
                        ? "The PDF contains no extractable text (it appears to be scanned or image-only). OCR is required; OCR is not available in this version."
                        : "The document contains no extractable text.");
            }

            await StageAsync(job, ProcessingStage.Chunking, cancellationToken);
            IReadOnlyList<ChunkDraft> chunks = DocumentChunker.Chunk(normalized, settings.Chunking);

            await StageAsync(job, ProcessingStage.Persisting, cancellationToken);
            List<string> warnings = [.. raw.Warnings];
            if (raw.PagesWithoutText.Count > 0)
            {
                warnings.Add($"{raw.PagesWithoutText.Count} page(s) contain images but no extractable text and may require OCR: " +
                    string.Join(", ", raw.PagesWithoutText.Take(50)) + (raw.PagesWithoutText.Count > 50 ? ", " + Chars.Ellipsis : "") + ".");
            }

            Guid? resultId = await PublishAsync(job, info, raw, normalized, chunks, warnings, settings);
            if (resultId is null)
            {
                return ProcessingOutcome.LeaseLost;
            }

            await AuditAsync(AuditActions.ProcessingCompleted, AuditOutcome.Success, info, job.JobId, new()
            {
                ["resultId"] = resultId.ToString(),
                ["engine"] = raw.Engine,
                ["blocks"] = normalized.Blocks.Count.ToString(CultureInfo.InvariantCulture),
                ["chunks"] = chunks.Count.ToString(CultureInfo.InvariantCulture),
                ["characters"] = normalized.Text.Length.ToString(CultureInfo.InvariantCulture),
                ["pagesRequiringOcr"] = raw.PagesWithoutText.Count.ToString(CultureInfo.InvariantCulture)
            });
            logger.LogInformation("Processing job {ProcessingJobId} completed: {BlockCount} blocks, {ChunkCount} chunks.",
                job.JobId, normalized.Blocks.Count, chunks.Count);
            return ProcessingOutcome.Completed;
        }
        catch (LeaseLostException)
        {
            logger.LogWarning("Processing job {ProcessingJobId} lost its lease; results were not published.", job.JobId);
            return ProcessingOutcome.LeaseLost;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (DocumentExtractionException exception)
        {
            return await RecordFailureAsync(job, info, exception.Code, exception.SafeMessage);
        }
        catch (Exception exception) when (exception is DbException or DbUpdateException or TimeoutException && exception is not DocumentExtractionException)
        {
            logger.LogError("Processing job {ProcessingJobId} failed with a database error ({ExceptionType}).", job.JobId, exception.GetType().Name);
            return await RecordFailureAsync(job, info, ProcessingFailureCode.DatabaseFailure, "A database error interrupted processing.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogError("Processing job {ProcessingJobId} failed with a storage error ({ExceptionType}).", job.JobId, exception.GetType().Name);
            return await RecordFailureAsync(job, info, ProcessingFailureCode.StorageFailure, "The stored file could not be read.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Only the exception type is logged: messages from parsers may quote document content.
            logger.LogError("Processing job {ProcessingJobId} failed unexpectedly ({ExceptionType}).", job.JobId, exception.GetType().Name);
            return await RecordFailureAsync(job, info, ProcessingFailureCode.UnexpectedFailure, "An unexpected error occurred while processing the document.");
        }
    }

    private async Task<byte[]> ReadVerifiedAsync(string storedFileIdentifier, string expectedSha256, long recordedSize,
        DocumentProcessingOptions settings, CancellationToken cancellationToken)
    {
        if (recordedSize > settings.MaximumFileBytes)
        {
            throw new DocumentExtractionException(ProcessingFailureCode.ProcessingLimitExceeded,
                $"The file is larger than the processing limit of {settings.MaximumFileBytes / (1024 * 1024.0):0.#} MiB.");
        }

        Stream? stream = await storage.OpenReadAsync(storedFileIdentifier, cancellationToken)
            ?? throw new DocumentExtractionException(ProcessingFailureCode.FileNotFound, "The stored file for this version is missing.");
        await using (stream)
        {
            using var buffer = new MemoryStream((int)Math.Min(recordedSize, settings.MaximumFileBytes));
            byte[] chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read > settings.MaximumFileBytes)
                {
                    throw new DocumentExtractionException(ProcessingFailureCode.ProcessingLimitExceeded,
                        "The stored file is larger than the processing limit.");
                }

                buffer.Write(chunk, 0, read);
            }

            byte[] content = buffer.ToArray();
            string actual = Convert.ToHexStringLower(SHA256.HashData(content));
            if (!string.Equals(actual, expectedSha256, StringComparison.Ordinal))
            {
                logger.LogError("Stored file failed its integrity check; processing refused.");
                throw new DocumentExtractionException(ProcessingFailureCode.IntegrityCheckFailed,
                    "The stored file does not match the checksum recorded at upload. It was not processed.");
            }

            return content;
        }
    }

    private static async Task<RawExtraction> ExtractAsync(IDocumentTextExtractor extractor, byte[] content,
        DocumentProcessingOptions settings, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(settings.ExtractionTimeout);
        try
        {
            // Extractors check the token between pages/elements; WaitAsync bounds the wait even if a parser stalls.
            return await Task.Run(() => extractor.Extract(content, settings.ExtractionLimits, timeout.Token), timeout.Token)
                .WaitAsync(settings.ExtractionTimeout + TimeoutGrace, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
            (exception is TimeoutException || (exception is OperationCanceledException && timeout.IsCancellationRequested)))
        {
            throw new DocumentExtractionException(ProcessingFailureCode.ExtractionTimeout,
                $"Text extraction did not finish within {settings.ExtractionTimeoutSeconds} seconds.");
        }
    }

    private async Task StageAsync(ClaimedJob job, ProcessingStage stage, CancellationToken cancellationToken)
    {
        if (!await queue.SetStageAsync(job.JobId, job.LeaseToken, stage, cancellationToken))
        {
            throw new LeaseLostException();
        }
    }

    /// <summary>
    /// Publishes the new generation atomically: the job row is locked and its lease re-checked, the previous active
    /// result is superseded, and the new result, blocks and chunks are inserted — all in one transaction. A stale
    /// worker (lease expired or job reclaimed) publishes nothing. Returns null when the lease was lost.
    /// </summary>
    private async Task<Guid?> PublishAsync(ClaimedJob job, JobInfo info, RawExtraction raw, NormalizedContent content,
        IReadOnlyList<ChunkDraft> chunks, List<string> warnings, DocumentProcessingOptions settings)
    {
        // Publication must not be abandoned half-way by shutdown: it is short and transactional.
        CancellationToken none = CancellationToken.None;
        await using var transaction = await db.Database.BeginTransactionAsync(none);
        DocumentProcessingJob? tracked = await queue.LockForUpdateAsync(job.JobId, none);
        DateTimeOffset now = clock.GetUtcNow();
        if (tracked is null || !tracked.HoldsLease(job.LeaseToken, now))
        {
            await transaction.RollbackAsync(none);
            return null;
        }

        List<DocumentProcessingResult> previous = await db.ProcessingResults
            .Where(r => r.DocumentVersionId == info.DocumentVersionId && r.IsActive).ToListAsync(none);
        foreach (DocumentProcessingResult old in previous)
        {
            old.Supersede(now);
        }

        await db.SaveChangesAsync(none);

        var result = new DocumentProcessingResult(info.DocumentId, info.DocumentVersionId, job.JobId, info.Generation, info.PipelineVersion,
            raw.Engine, raw.EngineVersion, raw.PageCount, content.Text.Length, TokenEstimator.Estimate(content.Text),
            content.Blocks.Count, chunks.Count, [.. warnings.Take(50)], [.. raw.PagesWithoutText], now, content.Metadata);
        db.ProcessingResults.Add(result);
        db.ContentBlocks.AddRange(content.Blocks.Select(b => new ExtractedContentBlock(result.Id, b.BlockIndex, b.Type, b.Text,
            b.PageNumber, b.HeadingLevel, b.SectionHeading, b.HeadingPath, b.ParagraphIndex, b.TableIndex, b.RowIndex,
            b.StartOffset, b.EndOffset, b.IsTableHeader)));
        db.DocumentChunks.AddRange(chunks.Select(c => new DocumentChunk(result.Id, info.DocumentId, info.DocumentVersionId,
            info.Generation, c.ChunkIndex, c.Text, c.EstimatedTokenCount, c.SectionHeading, c.HeadingPath, c.StartPage, c.EndPage,
            c.FirstBlockIndex, c.LastBlockIndex, c.FirstParagraphIndex, c.LastParagraphIndex, c.StartOffset, c.EndOffset,
            c.ContentHash, settings.PipelineVersion, now, c.Structure)));
        tracked.Complete(result.Id, job.LeaseToken, now);
        await db.SaveChangesAsync(none);
        await transaction.CommitAsync(none);
        return result.Id;
    }

    private async Task<ProcessingOutcome> RecordFailureAsync(ClaimedJob job, JobInfo info, ProcessingFailureCode code, string safeMessage)
    {
        CancellationToken none = CancellationToken.None;
        DocumentProcessingJob? tracked;
        try
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(none);
            tracked = await queue.LockForUpdateAsync(job.JobId, none);
            DateTimeOffset now = clock.GetUtcNow();
            if (tracked is null || !tracked.HoldsLease(job.LeaseToken, now))
            {
                await transaction.RollbackAsync(none);
                return ProcessingOutcome.LeaseLost;
            }

            if (code == ProcessingFailureCode.RequiresOcr)
            {
                tracked.RequireOcr(safeMessage, job.LeaseToken, now);
            }
            else
            {
                tracked.Fail(code, safeMessage, now + options.Value.RetryDelayFor(tracked.AttemptCount), job.LeaseToken, now);
            }

            await db.SaveChangesAsync(none);
            await transaction.CommitAsync(none);
        }
        catch (Exception exception) when (exception is DbException or DbUpdateException or InvalidOperationException)
        {
            // The lease will expire and recovery will return the job to the queue.
            logger.LogError("Processing job {ProcessingJobId} outcome could not be recorded ({ExceptionType}).", job.JobId, exception.GetType().Name);
            return ProcessingOutcome.LeaseLost;
        }

        ProcessingOutcome outcome = tracked.Status switch
        {
            ProcessingJobStatus.RequiresOcr => ProcessingOutcome.RequiresOcr,
            ProcessingJobStatus.Pending => ProcessingOutcome.RetryScheduled,
            _ => ProcessingOutcome.Failed
        };
        await AuditAsync(outcome == ProcessingOutcome.RequiresOcr ? AuditActions.ProcessingOcrRequired : AuditActions.ProcessingFailed,
            AuditOutcome.Failure, info, job.JobId, new()
            {
                ["failureCode"] = code.ToString(),
                ["attempt"] = tracked.AttemptCount.ToString(CultureInfo.InvariantCulture),
                ["willRetry"] = (outcome == ProcessingOutcome.RetryScheduled).ToString(),
                ["retryAtUtc"] = outcome == ProcessingOutcome.RetryScheduled ? tracked.AvailableAtUtc.ToString("O", CultureInfo.InvariantCulture) : null
            });
        logger.LogWarning("Processing job {ProcessingJobId} ended with {FailureCode} (attempt {Attempt}, outcome {Outcome}).",
            job.JobId, code, tracked.AttemptCount, outcome);
        return outcome;
    }

    private Task AuditAsync(string action, AuditOutcome outcome, JobInfo info, Guid jobId, Dictionary<string, string?> metadata)
    {
        metadata["versionId"] = info.DocumentVersionId.ToString();
        metadata["jobId"] = jobId.ToString();
        metadata["generation"] = info.Generation.ToString(CultureInfo.InvariantCulture);
        return audit.RecordAsync(action, outcome, "Document", info.DocumentId.ToString(), metadata, System);
    }
}
