using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Audit;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Application.Documents;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Processing;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Documents;
using SecurityPolicy.Domain.Processing;

namespace SecurityPolicy.Application.Processing;

public sealed record ProcessingQuery(
    string? Search = null, string? Status = null, string? FileType = null, Guid? CategoryId = null, string? Scope = null,
    string? Sort = null, string? Direction = null, int? Page = null, int? PageSize = null);

/// <summary>
/// Administrator processing management and content inspection, plus the employee-safe availability status.
/// Every administrator operation re-checks the Administrator role (the API policy is the first check), and every
/// content read is evaluated through <see cref="DocumentAccessPolicy"/> with at least Download level, because
/// extracted text reveals the file content.
/// </summary>
public interface IProcessingService
{
    Task<ProcessingSummaryResponse> GetSummaryAsync(CancellationToken cancellationToken);
    Task<Result<PagedResponse<ProcessingVersionRowResponse>>> ListAsync(ProcessingQuery query, CancellationToken cancellationToken);
    Task<Result<ProcessingVersionDetailsResponse>> GetVersionAsync(Guid versionId, CancellationToken cancellationToken);
    Task<Result<DocumentProcessingOverviewResponse>> GetDocumentAsync(Guid documentId, CancellationToken cancellationToken);
    Task<Result<ProcessingJobResponse>> GetJobAsync(Guid jobId, CancellationToken cancellationToken);
    Task<Result<ProcessingJobResponse>> RequestAsync(Guid versionId, ProcessingTrigger trigger, CancellationToken cancellationToken);
    Task<Result<ProcessingJobResponse>> CancelAsync(Guid jobId, CancellationToken cancellationToken);
    Task<Result<BackfillPreviewResponse>> GetBackfillPreviewAsync(CancellationToken cancellationToken);
    Task<Result<BackfillResponse>> BackfillAsync(BackfillRequest request, CancellationToken cancellationToken);
    Task<Result<ProcessingContentPageResponse<ContentBlockResponse>>> GetBlocksAsync(Guid versionId, int? generation, int? page, int? pageSize, CancellationToken cancellationToken);
    Task<Result<ProcessingContentPageResponse<ChunkResponse>>> GetChunksAsync(Guid versionId, int? generation, int? page, int? pageSize, CancellationToken cancellationToken);
    Task<Result<TextPreviewResponse>> GetTextPreviewAsync(Guid versionId, int? generation, CancellationToken cancellationToken);
    Task<Result<DocumentAvailabilityResponse>> GetAvailabilityAsync(Guid documentId, CancellationToken cancellationToken);
}

/// <summary>Creates jobs consistently for uploads, administrator requests and backfill.</summary>
public static class ProcessingJobs
{
    public static DocumentProcessingJob Create(Guid documentId, Guid versionId, int generation, ProcessingTrigger trigger,
        DocumentProcessingOptions options, Guid? requestedBy, DateTimeOffset now) =>
        new(documentId, versionId, generation, trigger, options.MaximumAttempts, options.PipelineVersion, requestedBy, now);

    public static string FileType(string contentType) => contentType switch
    {
        SupportedFileTypes.PdfContentType => "PDF",
        SupportedFileTypes.DocxContentType => "DOCX",
        _ => "Other"
    };
}

internal sealed class ProcessingService(
    IApplicationDbContext db,
    IAccessSubjectResolver subjects,
    IProcessingJobQueue queue,
    IProcessingSignal signal,
    IAuditService audit,
    IOptions<DocumentProcessingOptions> options,
    TimeProvider clock) : IProcessingService
{
    public const int MaximumPreviewCharacters = 20_000;
    public const int MaximumContentPageSize = 50;

    private sealed class VersionRow
    {
        public Guid DocumentId { get; init; }
        public string Title { get; init; } = string.Empty;
        public DocumentStatus DocumentStatus { get; init; }
        public string CategoryName { get; init; } = string.Empty;
        public Guid CategoryId { get; init; }
        public Guid? CurrentVersionId { get; init; }
        public Guid VersionId { get; init; }
        public int VersionNumber { get; init; }
        public string OriginalFileName { get; init; } = string.Empty;
        public string ContentType { get; init; } = string.Empty;
        public long FileSizeBytes { get; init; }
        public DateTimeOffset UploadedAtUtc { get; init; }
        public ProcessingJobStatus? LatestStatus { get; init; }
        public DateTimeOffset? LastProcessedAtUtc { get; init; }
    }

    private sealed record ActiveSummary(Guid VersionId, int ChunkCount, int Generation, DateTimeOffset CreatedAtUtc, string PipelineVersion,
        int? PageCount = null, int PagesRequiringOcr = 0, int OcrPages = 0, OcrStatus OcrStatus = OcrStatus.NotRequired);

    private sealed record OutdatedVersion(Guid VersionId, Guid DocumentId, int Generation);

    private sealed record ResultContext(Document Document, DocumentVersion Version, DocumentProcessingResult Result);

    public async Task<ProcessingSummaryResponse> GetSummaryAsync(CancellationToken cancellationToken)
    {
        var rows = await (from v in db.DocumentVersions.AsNoTracking()
                          join d in db.Documents.AsNoTracking() on v.DocumentId equals d.Id
                          select new
                          {
                              IsCurrent = d.CurrentVersionId == v.Id,
                              DocumentActive = d.Status == DocumentStatus.Active,
                              Latest = db.ProcessingJobs.Where(j => j.DocumentVersionId == v.Id).OrderByDescending(j => j.Generation)
                                  .Select(j => (ProcessingJobStatus?)j.Status).FirstOrDefault()
                          }).ToListAsync(cancellationToken);
        int activeChunks = await db.ProcessingResults.Where(r => r.IsActive).SumAsync(r => (int?)r.ChunkCount, cancellationToken) ?? 0;
        int outdated = await Outdated(currentOnly: true).CountAsync(cancellationToken);
        int Count(ProcessingJobStatus status) => rows.Count(r => r.Latest == status);
        return new ProcessingSummaryResponse(rows.Count, rows.Count(r => r.IsCurrent), rows.Count(r => r.Latest is null),
            Count(ProcessingJobStatus.Pending), Count(ProcessingJobStatus.Processing), Count(ProcessingJobStatus.Completed),
            Count(ProcessingJobStatus.Failed), Count(ProcessingJobStatus.RequiresOcr), Count(ProcessingJobStatus.Cancelled),
            rows.Count(r => r.IsCurrent && r.DocumentActive && r.Latest is null), activeChunks,
            options.Value.Enabled, options.Value.PipelineVersion, outdated);
    }

    public async Task<Result<PagedResponse<ProcessingVersionRowResponse>>> ListAsync(ProcessingQuery query, CancellationToken cancellationToken)
    {
        if (await RequireAdministratorAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        var (page, pageSize) = Paging.Normalize(query.Page, query.PageSize);
        IQueryable<VersionRow> rows = Rows();
        if (!string.Equals(query.Scope, "all", StringComparison.OrdinalIgnoreCase))
        {
            rows = rows.Where(r => r.CurrentVersionId == r.VersionId);
        }

        string? term = Paging.SearchTerm(query.Search);
        if (term is not null)
        {
            rows = rows.Where(r => r.Title.ToUpper().Contains(term) || r.OriginalFileName.ToUpper().Contains(term) ||
                r.CategoryName.ToUpper().Contains(term));
        }

        if (query.CategoryId is { } categoryId)
        {
            rows = rows.Where(r => r.CategoryId == categoryId);
        }

        string? fileType = query.FileType?.ToUpperInvariant() switch
        {
            "PDF" => SupportedFileTypes.PdfContentType,
            "DOCX" => SupportedFileTypes.DocxContentType,
            _ => null
        };
        if (fileType is not null)
        {
            rows = rows.Where(r => r.ContentType == fileType);
        }

        if (string.Equals(query.Status, "NotScheduled", StringComparison.OrdinalIgnoreCase))
        {
            rows = rows.Where(r => r.LatestStatus == null);
        }
        else if (Enum.TryParse(query.Status, true, out ProcessingJobStatus status) && Enum.IsDefined(status) &&
                 !int.TryParse(query.Status, out _))
        {
            rows = rows.Where(r => r.LatestStatus == status);
        }

        bool desc = query.Sort is null || Paging.IsDescending(query.Direction);
        rows = (query.Sort?.ToLowerInvariant()) switch
        {
            "title" => desc ? rows.OrderByDescending(r => r.Title).ThenByDescending(r => r.VersionNumber) : rows.OrderBy(r => r.Title).ThenBy(r => r.VersionNumber),
            "version" => desc ? rows.OrderByDescending(r => r.VersionNumber).ThenBy(r => r.Title) : rows.OrderBy(r => r.VersionNumber).ThenBy(r => r.Title),
            "status" => desc ? rows.OrderByDescending(r => r.LatestStatus).ThenBy(r => r.Title) : rows.OrderBy(r => r.LatestStatus).ThenBy(r => r.Title),
            "processed" => desc ? rows.OrderByDescending(r => r.LastProcessedAtUtc).ThenBy(r => r.Title) : rows.OrderBy(r => r.LastProcessedAtUtc).ThenBy(r => r.Title),
            _ => desc ? rows.OrderByDescending(r => r.UploadedAtUtc).ThenBy(r => r.VersionId) : rows.OrderBy(r => r.UploadedAtUtc).ThenBy(r => r.VersionId)
        };

        int total = await rows.CountAsync(cancellationToken);
        List<VersionRow> items = await rows.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken);
        IReadOnlyList<ProcessingVersionRowResponse> mapped = await MapRowsAsync(items, cancellationToken);
        return new PagedResponse<ProcessingVersionRowResponse>(mapped, page, pageSize, total);
    }

    public async Task<Result<ProcessingVersionDetailsResponse>> GetVersionAsync(Guid versionId, CancellationToken cancellationToken)
    {
        if (await RequireAdministratorAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        VersionRow? row = await Rows().SingleOrDefaultAsync(r => r.VersionId == versionId, cancellationToken);
        if (row is null)
        {
            return Errors.NotFound("document version");
        }

        var version = await db.DocumentVersions.AsNoTracking().Where(v => v.Id == versionId)
            .Select(v => new { v.Sha256 }).SingleAsync(cancellationToken);
        List<DocumentProcessingJob> jobs = await db.ProcessingJobs.AsNoTracking().Where(j => j.DocumentVersionId == versionId)
            .OrderByDescending(j => j.Generation).ToListAsync(cancellationToken);
        List<DocumentProcessingResult> results = await db.ProcessingResults.AsNoTracking().Where(r => r.DocumentVersionId == versionId)
            .OrderByDescending(r => r.Generation).ToListAsync(cancellationToken);
        int? currentNumber = row.CurrentVersionId is { } currentId
            ? await db.DocumentVersions.Where(v => v.Id == currentId).Select(v => (int?)v.VersionNumber).SingleOrDefaultAsync(cancellationToken)
            : null;
        Dictionary<Guid, string> names = await NamesAsync(jobs.Where(j => j.RequestedByUserId is not null).Select(j => j.RequestedByUserId!.Value), cancellationToken);
        DocumentProcessingResult? active = results.FirstOrDefault(r => r.IsActive);
        ProcessingVersionRowResponse summary = ToRow(row, jobs.FirstOrDefault(),
            active is null ? null : new ActiveSummary(versionId, active.ChunkCount, active.Generation, active.CreatedAtUtc, active.PipelineVersion,
                active.PageCount, active.PagesRequiringOcr.Length, active.OcrPages.Length, active.OcrStatus));
        return new ProcessingVersionDetailsResponse(summary, row.OriginalFileName, row.ContentType, version.Sha256,
            row.CurrentVersionId, currentNumber,
            jobs.Count == 0 ? null : ToJob(jobs[0], names), active is null ? null : ToResult(active),
            jobs.Select(j => ToJob(j, names)).ToList(), results.Select(ToResult).ToList());
    }

    public async Task<Result<DocumentProcessingOverviewResponse>> GetDocumentAsync(Guid documentId, CancellationToken cancellationToken)
    {
        if (await RequireAdministratorAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        if (!await db.Documents.AnyAsync(d => d.Id == documentId, cancellationToken))
        {
            return Errors.NotFound("document");
        }

        List<VersionRow> items = await Rows().Where(r => r.DocumentId == documentId).OrderByDescending(r => r.VersionNumber).ToListAsync(cancellationToken);
        return new DocumentProcessingOverviewResponse(documentId, await MapRowsAsync(items, cancellationToken));
    }

    public async Task<Result<ProcessingJobResponse>> GetJobAsync(Guid jobId, CancellationToken cancellationToken)
    {
        if (await RequireAdministratorAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        DocumentProcessingJob? job = await db.ProcessingJobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, cancellationToken);
        if (job is null)
        {
            return Errors.NotFound("processing job");
        }

        Dictionary<Guid, string> names = await NamesAsync(job.RequestedByUserId is { } id ? [id] : [], cancellationToken);
        return ToJob(job, names);
    }

    public async Task<Result<ProcessingJobResponse>> RequestAsync(Guid versionId, ProcessingTrigger trigger, CancellationToken cancellationToken)
    {
        if (await RequireAdministratorAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        if (trigger is not (ProcessingTrigger.Schedule or ProcessingTrigger.Retry or ProcessingTrigger.Reprocess))
        {
            return Errors.Validation("Unsupported processing request.");
        }

        var target = await (from v in db.DocumentVersions.AsNoTracking()
                            join d in db.Documents.AsNoTracking() on v.DocumentId equals d.Id
                            where v.Id == versionId
                            select new { v.Id, v.DocumentId, v.VersionNumber, d.Status }).SingleOrDefaultAsync(cancellationToken);
        if (target is null)
        {
            return Errors.NotFound("document version");
        }

        if (target.Status == DocumentStatus.Archived)
        {
            return Errors.Conflict("Archived documents are not processed. Restore the document first.", ErrorCodes.DocumentArchived);
        }

        DocumentProcessingJob? latest = await db.ProcessingJobs.AsNoTracking().Where(j => j.DocumentVersionId == versionId)
            .OrderByDescending(j => j.Generation).FirstOrDefaultAsync(cancellationToken);
        string? refusal = (trigger, latest?.Status) switch
        {
            (_, ProcessingJobStatus.Pending or ProcessingJobStatus.Processing) => "This version already has a queued or running processing job.",
            (ProcessingTrigger.Schedule, not null) => "This version has already been scheduled. Use retry or reprocess instead.",
            (ProcessingTrigger.Retry, null) => "This version has not been processed yet. Schedule it instead.",
            (ProcessingTrigger.Retry, ProcessingJobStatus.Completed or ProcessingJobStatus.RequiresOcr) => "Only failed or cancelled processing can be retried. Use reprocess instead.",
            (ProcessingTrigger.Reprocess, null) => "This version has not been processed yet. Schedule it instead.",
            (ProcessingTrigger.Reprocess, ProcessingJobStatus.Failed or ProcessingJobStatus.Cancelled) => "Use retry for failed or cancelled processing.",
            _ => null
        };
        if (refusal is not null)
        {
            return Errors.Conflict(refusal, ErrorCodes.ProcessingState);
        }

        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        DocumentProcessingJob job = ProcessingJobs.Create(target.DocumentId, versionId, (latest?.Generation ?? 0) + 1, trigger,
            options.Value, subject.UserId, clock.GetUtcNow());
        db.ProcessingJobs.Add(job);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (db.IsUniqueViolation(exception))
        {
            db.ChangeTracker.Clear();
            return Errors.Conflict("Another processing request for this version was made at the same time. Reload and try again.", ErrorCodes.ProcessingState);
        }

        signal.Notify();
        string action = trigger switch
        {
            ProcessingTrigger.Retry => AuditActions.ProcessingRetryRequested,
            ProcessingTrigger.Reprocess => AuditActions.ProcessingReprocessRequested,
            _ => AuditActions.ProcessingScheduled
        };
        await audit.RecordAsync(action, AuditOutcome.Success, "Document", target.DocumentId.ToString(), JobMetadata(job), cancellationToken: cancellationToken);
        return ToJob(job, await NamesAsync([subject.UserId], cancellationToken));
    }

    public async Task<Result<ProcessingJobResponse>> CancelAsync(Guid jobId, CancellationToken cancellationToken)
    {
        if (await RequireAdministratorAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        DocumentProcessingJob? job;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            // The row lock makes the worker's SKIP LOCKED claim pass over this job while it is being cancelled.
            job = await queue.LockForUpdateAsync(jobId, cancellationToken);
            if (job is null)
            {
                return Errors.NotFound("processing job");
            }

            if (job.Status != ProcessingJobStatus.Pending)
            {
                await transaction.RollbackAsync(cancellationToken);
                return Errors.Conflict(job.Status == ProcessingJobStatus.Processing
                    ? "Running jobs cannot be cancelled. Wait for the job to finish."
                    : "Only pending jobs can be cancelled.", ErrorCodes.ProcessingState);
            }

            job.Cancel(clock.GetUtcNow());
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        await audit.RecordAsync(AuditActions.ProcessingCancelled, AuditOutcome.Success, "Document", job.DocumentId.ToString(), JobMetadata(job),
            cancellationToken: cancellationToken);
        return ToJob(job, await NamesAsync(job.RequestedByUserId is { } id ? [id] : [], cancellationToken));
    }

    public async Task<Result<BackfillPreviewResponse>> GetBackfillPreviewAsync(CancellationToken cancellationToken)
    {
        if (await RequireAdministratorAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        return new BackfillPreviewResponse(await Eligible(currentOnly: true).CountAsync(cancellationToken),
            await Eligible(currentOnly: false).CountAsync(cancellationToken), options.Value.BackfillMaximumBatchSize,
            await Outdated(currentOnly: true).CountAsync(cancellationToken), await Outdated(currentOnly: false).CountAsync(cancellationToken),
            options.Value.PipelineVersion);
    }

    public async Task<Result<BackfillResponse>> BackfillAsync(BackfillRequest request, CancellationToken cancellationToken)
    {
        if (await RequireAdministratorAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        if (request.BatchSize < 1 || request.BatchSize > options.Value.BackfillMaximumBatchSize)
        {
            return Errors.Validation($"Choose a batch size between 1 and {options.Value.BackfillMaximumBatchSize}.", nameof(request.BatchSize));
        }

        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        List<OutdatedVersion> candidates = request.ReprocessOutdated
            ? await Outdated(request.CurrentVersionsOnly).Take(request.BatchSize).ToListAsync(cancellationToken)
            : await Eligible(request.CurrentVersionsOnly).OrderBy(v => v.UploadedAtUtc).ThenBy(v => v.Id)
                .Take(request.BatchSize).Select(v => new OutdatedVersion(v.Id, v.DocumentId, 0)).ToListAsync(cancellationToken);
        DateTimeOffset now = clock.GetUtcNow();
        int scheduled = 0;
        foreach (OutdatedVersion candidate in candidates)
        {
            // One insert per version: a concurrent request for the same version only skips that version (unique
            // indexes on the active job and on the generation).
            db.ProcessingJobs.Add(ProcessingJobs.Create(candidate.DocumentId, candidate.VersionId, candidate.Generation + 1,
                request.ReprocessOutdated ? ProcessingTrigger.Reprocess : ProcessingTrigger.Backfill, options.Value, subject.UserId, now));
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                scheduled++;
            }
            catch (DbUpdateException exception) when (db.IsUniqueViolation(exception))
            {
                db.ChangeTracker.Clear();
            }
        }

        int remaining = request.ReprocessOutdated
            ? await Outdated(request.CurrentVersionsOnly).CountAsync(cancellationToken)
            : await Eligible(request.CurrentVersionsOnly).CountAsync(cancellationToken);
        if (scheduled > 0)
        {
            signal.Notify();
        }

        await audit.RecordAsync(AuditActions.ProcessingBackfillScheduled, AuditOutcome.Success, "Processing", null,
            new Dictionary<string, string?>
            {
                ["mode"] = request.ReprocessOutdated ? "reprocess_outdated" : "unprocessed",
                ["pipelineVersion"] = options.Value.PipelineVersion,
                ["scheduled"] = scheduled.ToString(CultureInfo.InvariantCulture),
                ["batchSize"] = request.BatchSize.ToString(CultureInfo.InvariantCulture),
                ["currentVersionsOnly"] = request.CurrentVersionsOnly.ToString(),
                ["remainingEligible"] = remaining.ToString(CultureInfo.InvariantCulture)
            }, cancellationToken: cancellationToken);
        return new BackfillResponse(scheduled, remaining, request.CurrentVersionsOnly, request.ReprocessOutdated);
    }

    public async Task<Result<ProcessingContentPageResponse<ContentBlockResponse>>> GetBlocksAsync(Guid versionId, int? generation,
        int? page, int? pageSize, CancellationToken cancellationToken)
    {
        Result<ResultContext> context = await ResolveResultAsync(versionId, generation, "content", cancellationToken);
        if (!context.Succeeded)
        {
            return context.Error!;
        }

        var (p, size) = ContentPaging(page, pageSize);
        DocumentProcessingResult result = context.Value.Result;
        IQueryable<ExtractedContentBlock> blocks = db.ContentBlocks.AsNoTracking().Where(b => b.ResultId == result.Id);
        int total = await blocks.CountAsync(cancellationToken);
        List<ExtractedContentBlock> items = await blocks.OrderBy(b => b.BlockIndex).Skip((p - 1) * size).Take(size).ToListAsync(cancellationToken);
        return Page(context.Value, new PagedResponse<ContentBlockResponse>(items.Select(b => new ContentBlockResponse(b.BlockIndex,
            b.BlockType.ToString(), b.Text, b.PageNumber, b.HeadingLevel, b.SectionHeading, b.HeadingPath, b.ParagraphIndex, b.TableIndex,
            b.RowIndex, b.StartOffset, b.EndOffset, b.IsTableHeader)).ToList(), p, size, total));
    }

    public async Task<Result<ProcessingContentPageResponse<ChunkResponse>>> GetChunksAsync(Guid versionId, int? generation,
        int? page, int? pageSize, CancellationToken cancellationToken)
    {
        Result<ResultContext> context = await ResolveResultAsync(versionId, generation, "chunks", cancellationToken);
        if (!context.Succeeded)
        {
            return context.Error!;
        }

        var (p, size) = ContentPaging(page, pageSize);
        DocumentProcessingResult result = context.Value.Result;
        IQueryable<DocumentChunk> chunks = db.DocumentChunks.AsNoTracking().Where(c => c.ResultId == result.Id);
        int total = await chunks.CountAsync(cancellationToken);
        List<DocumentChunk> items = await chunks.OrderBy(c => c.ChunkIndex).Skip((p - 1) * size).Take(size).ToListAsync(cancellationToken);
        string? category = await db.DocumentCategories.AsNoTracking().Where(c => c.Id == context.Value.Document.CategoryId)
            .Select(c => c.Name).SingleOrDefaultAsync(cancellationToken);
        var embedding = new EmbeddingContext(context.Value.Document.Title, category, context.Value.Version.VersionNumber,
            result.DeclaredIdentifier, result.DeclaredVersion);
        return Page(context.Value, new PagedResponse<ChunkResponse>(items.Select(c => ToChunk(c, embedding, result.DetectedTitle)).ToList(),
            p, size, total));
    }

    /// <summary>
    /// Chunk with its source reference, the sections and table rows it covers (pipeline 2.0+) and the context header
    /// Phase 4 will prepend to the chunk text for embedding. The chunk text itself is returned unchanged.
    /// </summary>
    private static ChunkResponse ToChunk(DocumentChunk c, EmbeddingContext embedding, string? detectedTitle)
    {
        ChunkStructure? structure = c.Structure;
        return new ChunkResponse(c.Id, c.ChunkIndex, c.Text, c.CharacterCount, c.EstimatedTokenCount, c.SectionHeading, c.HeadingPath,
            c.StartPage, c.EndPage, c.FirstBlockIndex, c.LastBlockIndex, c.FirstParagraphIndex, c.LastParagraphIndex, c.StartOffset,
            c.EndOffset, c.ContentHash, c.Generation, c.PipelineVersion,
            CitationFormatter.SourceReference(c.StartPage, c.EndPage, c.SectionHeading, c.FirstParagraphIndex, c.LastParagraphIndex, structure),
            structure?.Sections.Select((s, i) => new ChunkSectionResponse(s.HeadingPath, s.Heading, s.HeadingLevel, s.HeadingBlockIndex,
                s.SectionEndBlockIndex, s.SectionEstimatedTokens, s.FirstBlockIndex, s.LastBlockIndex, s.StartOffset, s.EndOffset,
                s.StartPage, s.EndPage, s.FirstParagraphIndex, s.LastParagraphIndex, s.EstimatedTokens, s.IsFrontMatter, s.IsOverlapOnly,
                i == structure.PrimarySectionIndex, CitationFormatter.SectionReference(s))).ToList(),
            structure?.Tables.Select(t => new ChunkTableResponse(t.TableIndex, t.FirstRowIndex, t.LastRowIndex, t.HeaderRowIndex,
                t.HeaderText, t.HeaderInChunk)).ToList(),
            structure?.ContentStartOffset,
            EmbeddingInput.Header(embedding, c.HeadingPath, structure, detectedTitle));
    }

    public async Task<Result<TextPreviewResponse>> GetTextPreviewAsync(Guid versionId, int? generation, CancellationToken cancellationToken)
    {
        Result<ResultContext> context = await ResolveResultAsync(versionId, generation, "preview", cancellationToken);
        if (!context.Succeeded)
        {
            return context.Error!;
        }

        DocumentProcessingResult result = context.Value.Result;
        List<string> texts = await db.ContentBlocks.AsNoTracking()
            .Where(b => b.ResultId == result.Id && b.StartOffset < MaximumPreviewCharacters)
            .OrderBy(b => b.BlockIndex).Select(b => b.Text).ToListAsync(cancellationToken);
        string text = string.Join(NormalizedContent.BlockSeparator, texts);
        bool truncated = result.CharacterCount > MaximumPreviewCharacters;
        if (text.Length > MaximumPreviewCharacters)
        {
            text = text[..MaximumPreviewCharacters];
            if (char.IsHighSurrogate(text[^1]))
            {
                text = text[..^1];
            }
        }

        return new TextPreviewResponse(context.Value.Document.Id, context.Value.Document.Title, versionId, context.Value.Version.VersionNumber,
            result.Id, result.Generation, text, result.CharacterCount, truncated);
    }

    public async Task<Result<DocumentAvailabilityResponse>> GetAvailabilityAsync(Guid documentId, CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        Document? document = await db.Documents.AsNoTracking().Include(d => d.Permissions)
            .SingleOrDefaultAsync(d => d.Id == documentId, cancellationToken);
        if (document is null || DocumentAccessPolicy.Evaluate(document, document.Permissions, subject) == DocumentAccessLevel.None)
        {
            if (document is not null)
            {
                await audit.RecordAsync(AuditActions.DocumentAccessDenied, AuditOutcome.Denied, "Document", documentId.ToString(),
                    new Dictionary<string, string?> { ["operation"] = "availability" }, cancellationToken: cancellationToken);
            }

            return Errors.NotFound("document");
        }

        if (document.CurrentVersionId is not { } currentId)
        {
            return new DocumentAvailabilityResponse(documentId, null, "NotIndexed", "This document has no uploaded version.");
        }

        int versionNumber = await db.DocumentVersions.Where(v => v.Id == currentId).Select(v => v.VersionNumber).SingleAsync(cancellationToken);
        bool indexed = await db.ProcessingResults.AnyAsync(r => r.DocumentVersionId == currentId && r.IsActive, cancellationToken);
        ProcessingJobStatus? latest = await db.ProcessingJobs.Where(j => j.DocumentVersionId == currentId).OrderByDescending(j => j.Generation)
            .Select(j => (ProcessingJobStatus?)j.Status).FirstOrDefaultAsync(cancellationToken);
        return latest is ProcessingJobStatus.Pending or ProcessingJobStatus.Processing
            ? new DocumentAvailabilityResponse(documentId, versionNumber, "Processing", $"Version {versionNumber} is being prepared for search.")
            : indexed
                ? new DocumentAvailabilityResponse(documentId, versionNumber, "Indexed", $"Version {versionNumber} has been prepared for search.")
                : new DocumentAvailabilityResponse(documentId, versionNumber, "NotIndexed", $"Version {versionNumber} has not been prepared for search yet.");
    }

    // ---- helpers ----

    private IQueryable<VersionRow> Rows() =>
        from v in db.DocumentVersions.AsNoTracking()
        join d in db.Documents.AsNoTracking() on v.DocumentId equals d.Id
        select new VersionRow
        {
            DocumentId = d.Id,
            Title = d.Title,
            DocumentStatus = d.Status,
            CategoryId = d.CategoryId,
            CategoryName = d.Category!.Name,
            CurrentVersionId = d.CurrentVersionId,
            VersionId = v.Id,
            VersionNumber = v.VersionNumber,
            OriginalFileName = v.OriginalFileName,
            ContentType = v.ContentType,
            FileSizeBytes = v.FileSizeBytes,
            UploadedAtUtc = v.UploadedAtUtc,
            LatestStatus = db.ProcessingJobs.Where(j => j.DocumentVersionId == v.Id).OrderByDescending(j => j.Generation)
                .Select(j => (ProcessingJobStatus?)j.Status).FirstOrDefault(),
            LastProcessedAtUtc = db.ProcessingJobs.Where(j => j.DocumentVersionId == v.Id && j.CompletedAtUtc != null).Max(j => j.CompletedAtUtc)
        };

    /// <summary>
    /// Versions of active documents whose latest processing finished (Completed or RequiresOcr) with an older
    /// pipeline version: candidates for the administrator's explicit "reprocess with the current pipeline" action.
    /// </summary>
    private IQueryable<OutdatedVersion> Outdated(bool currentOnly)
    {
        string pipeline = options.Value.PipelineVersion;
        return from v in db.DocumentVersions
               join d in db.Documents on v.DocumentId equals d.Id
               where d.Status == DocumentStatus.Active && (!currentOnly || d.CurrentVersionId == v.Id)
               let latest = db.ProcessingJobs.Where(j => j.DocumentVersionId == v.Id).OrderByDescending(j => j.Generation).FirstOrDefault()
               where latest != null && (latest.Status == ProcessingJobStatus.Completed || latest.Status == ProcessingJobStatus.RequiresOcr) &&
                     latest.PipelineVersion != pipeline
               orderby v.UploadedAtUtc, v.Id
               select new OutdatedVersion(v.Id, v.DocumentId, latest.Generation);
    }

    private IQueryable<DocumentVersion> Eligible(bool currentOnly) =>
        from v in db.DocumentVersions
        join d in db.Documents on v.DocumentId equals d.Id
        where d.Status == DocumentStatus.Active && (!currentOnly || d.CurrentVersionId == v.Id) &&
              !db.ProcessingJobs.Any(j => j.DocumentVersionId == v.Id)
        select v;

    private async Task<IReadOnlyList<ProcessingVersionRowResponse>> MapRowsAsync(List<VersionRow> items, CancellationToken cancellationToken)
    {
        List<Guid> ids = items.Select(i => i.VersionId).ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        Dictionary<Guid, DocumentProcessingJob> latest = (await db.ProcessingJobs.AsNoTracking()
                .Where(j => ids.Contains(j.DocumentVersionId)).ToListAsync(cancellationToken))
            .GroupBy(j => j.DocumentVersionId).ToDictionary(g => g.Key, g => g.MaxBy(j => j.Generation)!);
        Dictionary<Guid, ActiveSummary> active = (await db.ProcessingResults.AsNoTracking()
                .Where(r => ids.Contains(r.DocumentVersionId) && r.IsActive)
                .Select(r => new ActiveSummary(r.DocumentVersionId, r.ChunkCount, r.Generation, r.CreatedAtUtc, r.PipelineVersion, r.PageCount, r.PagesRequiringOcr.Length, r.OcrPages.Length, r.OcrStatus)).ToListAsync(cancellationToken))
            .ToDictionary(r => r.VersionId);
        return items.Select(i => ToRow(i, latest.GetValueOrDefault(i.VersionId), active.GetValueOrDefault(i.VersionId))).ToList();
    }

    private ProcessingVersionRowResponse ToRow(VersionRow row, DocumentProcessingJob? latest, ActiveSummary? active)
    {
        bool documentActive = row.DocumentStatus == DocumentStatus.Active;
        ProcessingJobStatus? status = latest?.Status;
        var actions = new ProcessingActions(
            CanSchedule: documentActive && latest is null,
            CanRetry: documentActive && status is ProcessingJobStatus.Failed or ProcessingJobStatus.Cancelled,
            CanReprocess: documentActive && status is ProcessingJobStatus.Completed or ProcessingJobStatus.RequiresOcr,
            CanCancel: status is ProcessingJobStatus.Pending);
        return new ProcessingVersionRowResponse(row.DocumentId, row.Title, row.DocumentStatus.ToString(), row.CategoryName, row.VersionId,
            row.VersionNumber, row.CurrentVersionId == row.VersionId, ProcessingJobs.FileType(row.ContentType), row.FileSizeBytes,
            row.UploadedAtUtc, status?.ToString() ?? "NotScheduled", latest?.Stage.ToString(), latest?.AttemptCount ?? 0,
            active?.ChunkCount, active?.Generation, row.LastProcessedAtUtc, latest?.Id, latest?.FailureCode?.ToString(), actions,
            active?.PipelineVersion, active is not null && active.PipelineVersion != options.Value.PipelineVersion,
            active is null ? null : TextCoverage.Classify(active.PageCount, active.PagesRequiringOcr - active.OcrPages),
            active?.OcrStatus.ToString());
    }

    private static ProcessingJobResponse ToJob(DocumentProcessingJob job, IReadOnlyDictionary<Guid, string> names) =>
        new(job.Id, job.Generation, job.Trigger.ToString(), job.Status.ToString(), job.Stage.ToString(), job.AttemptCount,
            job.MaximumAttempts, job.PipelineVersion, job.CreatedAtUtc, job.AvailableAtUtc, job.StartedAtUtc, job.CompletedAtUtc,
            job.LastAttemptAtUtc,
            job.StartedAtUtc is { } started && job.CompletedAtUtc is { } completed ? Math.Round((completed - started).TotalSeconds, 2) : null,
            job.FailureCode?.ToString(), job.SafeFailureMessage,
            job.RequestedByUserId is { } id ? names.GetValueOrDefault(id, "Unknown user") : "System",
            job.ResultId);

    private ProcessingResultResponse ToResult(DocumentProcessingResult r) =>
        new(r.Id, r.JobId, r.Generation, r.IsActive, r.ExtractionEngine, r.ExtractionEngineVersion, r.PipelineVersion, r.PageCount,
            r.CharacterCount, r.EstimatedTokenCount, r.ContentBlockCount, r.ChunkCount, r.Warnings, r.PagesRequiringOcr,
            r.CreatedAtUtc, r.SupersededAtUtc,
            r.DetectedTitle, r.DeclaredIdentifier, r.DeclaredVersion, r.PipelineVersion == options.Value.PipelineVersion,
            TextCoverage.Classify(r.PageCount, r.PagesRequiringOcr.Except(r.OcrPages).Count()),
            r.OcrStatus.ToString(), r.OcrPages, r.OcrMeanConfidence, r.OcrEngine, r.OcrMilliseconds);

    private async Task<Result<ResultContext>> ResolveResultAsync(Guid versionId, int? generation, string operation, CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        DocumentVersion? version = await db.DocumentVersions.AsNoTracking().SingleOrDefaultAsync(v => v.Id == versionId, cancellationToken);
        Document? document = version is null ? null : await db.Documents.AsNoTracking().Include(d => d.Permissions)
            .SingleOrDefaultAsync(d => d.Id == version.DocumentId, cancellationToken);
        if (version is null || document is null)
        {
            return Errors.NotFound("document version");
        }

        // Extracted text discloses file content, so the established Download level is required (administrators: Manage).
        if (DocumentAccessPolicy.Evaluate(document, document.Permissions, subject) < DocumentAccessLevel.Download)
        {
            await audit.RecordAsync(AuditActions.DocumentAccessDenied, AuditOutcome.Denied, "Document", document.Id.ToString(),
                new Dictionary<string, string?> { ["operation"] = "processing." + operation, ["versionId"] = versionId.ToString() },
                cancellationToken: cancellationToken);
            return Errors.NotFound("document version");
        }

        IQueryable<DocumentProcessingResult> results = db.ProcessingResults.AsNoTracking().Where(r => r.DocumentVersionId == versionId);
        DocumentProcessingResult? result = generation is { } g
            ? await results.SingleOrDefaultAsync(r => r.Generation == g, cancellationToken)
            : await results.SingleOrDefaultAsync(r => r.IsActive, cancellationToken);
        if (result is null)
        {
            return new AppError(ErrorKind.NotFound, ErrorCodes.ProcessingNotAvailable,
                generation is null ? "This version has no published processing result yet." : "No processing result exists for that generation.");
        }

        return new ResultContext(document, version, result);
    }

    private static ProcessingContentPageResponse<T> Page<T>(ResultContext context, PagedResponse<T> page) =>
        new(context.Document.Id, context.Document.Title, context.Version.Id, context.Version.VersionNumber, context.Result.Id,
            context.Result.Generation, context.Result.IsActive, page);

    private static (int Page, int PageSize) ContentPaging(int? page, int? pageSize) =>
        (Math.Max(1, page ?? 1), Math.Clamp(pageSize ?? 20, 1, MaximumContentPageSize));

    private async Task<AppError?> RequireAdministratorAsync(CancellationToken cancellationToken) =>
        (await subjects.ResolveAsync(cancellationToken)).IsAdministrator ? null : Errors.Forbidden();

    private async Task<Dictionary<Guid, string>> NamesAsync(IEnumerable<Guid> userIds, CancellationToken cancellationToken)
    {
        List<Guid> ids = userIds.Distinct().ToList();
        return ids.Count == 0
            ? []
            : (await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).Select(u => new { u.Id, u.FirstName, u.LastName }).ToListAsync(cancellationToken))
                .ToDictionary(u => u.Id, u => $"{u.FirstName} {u.LastName}".Trim());
    }

    private static Dictionary<string, string?> JobMetadata(DocumentProcessingJob job) => new()
    {
        ["versionId"] = job.DocumentVersionId.ToString(),
        ["jobId"] = job.Id.ToString(),
        ["generation"] = job.Generation.ToString(CultureInfo.InvariantCulture),
        ["trigger"] = job.Trigger.ToString()
    };
}
