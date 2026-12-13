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
    ILogger<DocumentProcessor> logger,
    IOptions<Ai.AiOptions> aiOptions,
    Indexing.IEmbeddingSignal embeddingSignal,
    Notifications.INotificationPublisher notifications,
    IOcrEngine ocr) : IDocumentProcessor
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
            (raw, OcrSummary ocrSummary, List<string> ocrWarnings) = await RecognizeAsync(job, raw, content, settings.Ocr, cancellationToken);

            await StageAsync(job, ProcessingStage.Normalizing, cancellationToken);
            NormalizedContent normalized = ContentAssembler.Assemble(raw.Blocks, settings.ExtractionLimits);
            if (normalized.Blocks.Count == 0)
            {
                bool needsOcr = raw.PageCount is not null || raw.HasImagesWithoutText;
                throw new DocumentExtractionException(
                    needsOcr ? ProcessingFailureCode.RequiresOcr : ProcessingFailureCode.NoExtractableText,
                    !needsOcr ? "The document contains no extractable text."
                    : ocrSummary.Status switch
                    {
                        OcrStatus.Disabled => "The PDF contains no extractable text (it appears to be scanned or image-only). OCR is required but disabled in the configuration.",
                        OcrStatus.Unavailable => "The PDF contains no extractable text (it appears to be scanned or image-only). OCR is required but the OCR engine or its language data is not installed.",
                        _ => "The PDF contains no extractable text and OCR did not produce usable text (the scan may be unreadable or below the confidence threshold)."
                    });
            }

            await StageAsync(job, ProcessingStage.Chunking, cancellationToken);
            IReadOnlyList<ChunkDraft> chunks = DocumentChunker.Chunk(normalized, settings.Chunking);

            await StageAsync(job, ProcessingStage.Persisting, cancellationToken);
            List<string> warnings = [.. raw.Warnings, .. ocrWarnings];
            List<int> uncovered = [.. raw.PagesWithoutText.Except(ocrSummary.Pages)];
            if (uncovered.Count > 0)
            {
                string reason = ocrSummary.Status switch
                {
                    OcrStatus.Disabled => "OCR is disabled in the configuration",
                    OcrStatus.Unavailable => "the OCR engine or its language data is not installed",
                    _ => "OCR did not recognize them"
                };
                warnings.Add($"{uncovered.Count} page(s) are images or images of text with little or no extractable text and are not searchable ({reason}): " +
                    string.Join(", ", uncovered.Take(50)) + (uncovered.Count > 50 ? ", " + Chars.Ellipsis : "") + ".");
                if (TextCoverage.Classify(raw.PageCount, uncovered.Count) == TextCoverage.ImageBased)
                {
                    warnings.Add("Most pages are images of text: only the remaining text (often titles, headers or footers) can be " +
                        "searched or cited by the AI assistant. Prefer a text-based edition of this document.");
                }
            }

            Guid? resultId = await PublishAsync(job, info, raw, normalized, chunks, warnings, settings, ocrSummary);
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
                ["pagesRequiringOcr"] = raw.PagesWithoutText.Count.ToString(CultureInfo.InvariantCulture),
                ["ocrStatus"] = ocrSummary.Status.ToString(),
                ["ocrPages"] = ocrSummary.Pages.Length.ToString(CultureInfo.InvariantCulture)
            });
            if (ocrSummary.Status is OcrStatus.Failed or OcrStatus.Partial or OcrStatus.Unavailable)
            {
                await notifications.PublishAdministratorsAsync(Domain.Notifications.NotificationType.OcrIssue, info.DocumentId, CancellationToken.None);
            }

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

    /// <summary>Lowest OCR confidence of the OCR blocks a chunk covers; null when all its text was read from the file.</summary>
    private static double? ChunkOcrConfidence(NormalizedContent content, ChunkDraft chunk)
    {
        double? lowest = null;
        for (int i = chunk.FirstBlockIndex; i <= chunk.LastBlockIndex && i < content.Blocks.Count; i++)
        {
            if (content.Blocks[i].OcrConfidence is double confidence)
            {
                lowest = lowest is null ? confidence : Math.Min(lowest.Value, confidence);
            }
        }

        return lowest;
    }

    /// <summary>
    /// OCR of the pages the extractor flagged (PDF only). Never fails the job: when OCR is disabled, not installed,
    /// times out or fails, the pages stay reported as needing OCR and the file text is published as before.
    /// </summary>
    private async Task<(RawExtraction Raw, OcrSummary Summary, List<string> Warnings)> RecognizeAsync(ClaimedJob job, RawExtraction raw,
        byte[] content, OcrOptions settings, CancellationToken cancellationToken)
    {
        if (raw.PageCount is null || raw.PagesWithoutText.Count == 0)
        {
            return (raw, OcrSummary.NotRequired, []);
        }

        if (!settings.Enabled)
        {
            return (raw, OcrMerge.NotRun(OcrStatus.Disabled), []);
        }

        (bool available, string? reason) = ocr.CheckAvailability();
        if (!available)
        {
            logger.LogWarning("OCR is enabled but not available: {Reason}", reason);
            return (raw, OcrMerge.NotRun(OcrStatus.Unavailable), [$"OCR is not available: {reason}"]);
        }

        await StageAsync(job, ProcessingStage.RecognizingText, cancellationToken);
        List<int> pages = [.. raw.PagesWithoutText.Order().Take(settings.MaximumPages)];
        OcrEngineResult result = await ocr.RecognizeAsync(content, pages, cancellationToken);
        logger.LogInformation("OCR of {PageCount} page(s) finished in {Milliseconds} ms ({Failure}).", pages.Count, result.Milliseconds, result.Failure);
        OcrMerge.Outcome merged = OcrMerge.Merge(raw, pages, result, settings);
        return (merged.Extraction, merged.Summary, [.. merged.Warnings]);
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
        IReadOnlyList<ChunkDraft> chunks, List<string> warnings, DocumentProcessingOptions settings, OcrSummary ocrSummary)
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
            content.Blocks.Count, chunks.Count, [.. warnings.Take(50)], [.. raw.PagesWithoutText], now, content.Metadata, ocrSummary);
        db.ProcessingResults.Add(result);
        db.ContentBlocks.AddRange(content.Blocks.Select(b => new ExtractedContentBlock(result.Id, b.BlockIndex, b.Type, b.Text,
            b.PageNumber, b.HeadingLevel, b.SectionHeading, b.HeadingPath, b.ParagraphIndex, b.TableIndex, b.RowIndex,
            b.StartOffset, b.EndOffset, b.IsTableHeader, b.OcrConfidence)));
        db.DocumentChunks.AddRange(chunks.Select(c => new DocumentChunk(result.Id, info.DocumentId, info.DocumentVersionId,
            info.Generation, c.ChunkIndex, c.Text, c.EstimatedTokenCount, c.SectionHeading, c.HeadingPath, c.StartPage, c.EndPage,
            c.FirstBlockIndex, c.LastBlockIndex, c.FirstParagraphIndex, c.LastParagraphIndex, c.StartOffset, c.EndOffset,
            c.ContentHash, settings.PipelineVersion, now, c.Structure, ChunkOcrConfidence(content, c))));
        tracked.Complete(result.Id, job.LeaseToken, now);
        // Phase 4: the embedding job is created atomically with the publication, so a published result is never
        // left without indexing work (also after a crash right after commit).
        Ai.AiOptions ai = aiOptions.Value;
        bool scheduleIndexing = ai.Enabled && ai.Indexing.AutoIndexPublishedResults && chunks.Count > 0;
        if (scheduleIndexing)
        {
            db.EmbeddingJobs.Add(Indexing.EmbeddingJobs.Create(info.DocumentId, info.DocumentVersionId, result.Id, info.Generation, chunks.Count,
                ai.Embedding.Space, Domain.Ai.EmbeddingJobTrigger.Published, ai.Indexing, null, now));
        }

        await db.SaveChangesAsync(none);
        await transaction.CommitAsync(none);
        if (scheduleIndexing)
        {
            embeddingSignal.Notify();
        }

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
        if (outcome is ProcessingOutcome.Failed or ProcessingOutcome.RequiresOcr)
        {
            await notifications.PublishAdministratorsAsync(outcome == ProcessingOutcome.RequiresOcr
                ? Domain.Notifications.NotificationType.OcrIssue : Domain.Notifications.NotificationType.ProcessingFailed, info.DocumentId, CancellationToken.None);
        }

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
