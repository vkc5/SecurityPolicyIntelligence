namespace SecurityPolicy.Domain.Processing;

/// <summary>
/// Final or in-flight state of one processing job. A job is one attempt sequence (with automatic retries) for one
/// document version and one processing generation. Terminal states never change again; retry and reprocessing
/// always create a new job with the next generation number.
/// </summary>
public enum ProcessingJobStatus
{
    Pending = 0,
    Processing = 1,
    Completed = 2,
    Failed = 3,
    RequiresOcr = 4,
    Cancelled = 5
}

/// <summary>The step a job is in (or reached). Stages are reported as they happen, never as fabricated percentages.</summary>
public enum ProcessingStage
{
    Waiting = 0,
    Validating = 1,
    Extracting = 2,
    Normalizing = 3,
    Chunking = 4,
    Persisting = 5,
    Completed = 6,
    RecognizingText = 7
}

/// <summary>Outcome of optical character recognition for a processing result.</summary>
public enum OcrStatus
{
    /// <summary>No page needed OCR (or the file is not a PDF).</summary>
    NotRequired = 0,

    /// <summary>Every page that needed OCR was recognized.</summary>
    Completed = 1,

    /// <summary>Some pages were recognized; others failed, exceeded a limit or produced no usable text.</summary>
    Partial = 2,

    /// <summary>OCR could not recognize the pages (engine error, timeout or memory limit).</summary>
    Failed = 3,

    /// <summary>Pages need OCR but OCR is disabled in the configuration.</summary>
    Disabled = 4,

    /// <summary>Pages need OCR but the OCR engine or its language data is not installed.</summary>
    Unavailable = 5,

    /// <summary>OCR ran without errors but the image pages contain no recognizable text (photos, diagrams, decoration).</summary>
    NoTextFound = 6
}

/// <summary>Why a job was created.</summary>
public enum ProcessingTrigger
{
    Upload = 0,
    NewVersion = 1,
    Backfill = 2,
    Schedule = 3,
    Retry = 4,
    Reprocess = 5
}

/// <summary>Sanitized failure categories. Stable names: they are stored and shown to administrators.</summary>
public enum ProcessingFailureCode
{
    FileNotFound = 0,
    IntegrityCheckFailed = 1,
    UnsupportedFormat = 2,
    InvalidDocument = 3,
    PasswordProtected = 4,
    NoExtractableText = 5,
    RequiresOcr = 6,
    ExtractionTimeout = 7,
    ProcessingLimitExceeded = 8,
    DatabaseFailure = 9,
    StorageFailure = 10,
    UnexpectedFailure = 11,
    ProcessingInterrupted = 12
}

public static class ProcessingFailures
{
    /// <summary>
    /// Transient categories that may succeed on a later attempt. Everything else describes the file itself
    /// (corrupt, encrypted, scanned, over a limit) and is never retried automatically.
    /// </summary>
    public static bool IsRetryable(ProcessingFailureCode code) => code is
        ProcessingFailureCode.DatabaseFailure or
        ProcessingFailureCode.StorageFailure or
        ProcessingFailureCode.ExtractionTimeout or
        ProcessingFailureCode.UnexpectedFailure;
}

/// <summary>Kinds of structured content extracted from a document.</summary>
public enum ContentBlockType
{
    Heading = 0,
    Paragraph = 1,
    ListItem = 2,
    TableRow = 3
}

/// <summary>
/// Durable unit of processing work stored in PostgreSQL (the authoritative queue). Workers claim pending jobs
/// atomically and hold a time-limited lease identified by <see cref="LeaseToken"/>; a worker may only change a job
/// while it still holds the lease, so a stale worker whose lease expired cannot publish results.
/// </summary>
public sealed class DocumentProcessingJob
{
    public const int FailureMessageMaxLength = 500;
    public const int WorkerIdentifierMaxLength = 100;
    public const int PipelineVersionMaxLength = 40;

    private DocumentProcessingJob() { }

    public DocumentProcessingJob(Guid documentId, Guid documentVersionId, int generation, ProcessingTrigger trigger,
        int maximumAttempts, string pipelineVersion, Guid? requestedByUserId, DateTimeOffset now)
    {
        if (generation < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(generation));
        }

        if (maximumAttempts is < 1 or > 20)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumAttempts));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(pipelineVersion);
        Id = Guid.NewGuid();
        DocumentId = documentId;
        DocumentVersionId = documentVersionId;
        Generation = generation;
        Trigger = trigger;
        MaximumAttempts = maximumAttempts;
        PipelineVersion = pipelineVersion.Length <= PipelineVersionMaxLength ? pipelineVersion : pipelineVersion[..PipelineVersionMaxLength];
        RequestedByUserId = requestedByUserId;
        Status = ProcessingJobStatus.Pending;
        Stage = ProcessingStage.Waiting;
        CreatedAtUtc = now;
        AvailableAtUtc = now;
        UpdatedAtUtc = now;
    }

    public Guid Id { get; private set; }
    public Guid DocumentId { get; private set; }
    public Guid DocumentVersionId { get; private set; }
    public int Generation { get; private set; }
    public ProcessingTrigger Trigger { get; private set; }
    public ProcessingJobStatus Status { get; private set; }
    public ProcessingStage Stage { get; private set; }
    public int AttemptCount { get; private set; }
    public int MaximumAttempts { get; private set; }
    public string PipelineVersion { get; private set; } = string.Empty;
    public Guid? RequestedByUserId { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset AvailableAtUtc { get; private set; }
    public DateTimeOffset? StartedAtUtc { get; private set; }
    public DateTimeOffset? CompletedAtUtc { get; private set; }
    public DateTimeOffset? LastAttemptAtUtc { get; private set; }
    public DateTimeOffset? LeaseExpiresAtUtc { get; private set; }
    public Guid? LeaseToken { get; private set; }
    public string? WorkerIdentifier { get; private set; }
    public ProcessingFailureCode? FailureCode { get; private set; }
    public string? SafeFailureMessage { get; private set; }
    public Guid? ResultId { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public bool IsTerminal => Status is ProcessingJobStatus.Completed or ProcessingJobStatus.Failed or
        ProcessingJobStatus.RequiresOcr or ProcessingJobStatus.Cancelled;

    public bool HoldsLease(Guid leaseToken, DateTimeOffset now) =>
        Status == ProcessingJobStatus.Processing && LeaseToken == leaseToken && LeaseExpiresAtUtc > now;

    /// <summary>Pending → Processing. Mirrors the atomic SQL claim used by the queue.</summary>
    public void Claim(string workerIdentifier, Guid leaseToken, DateTimeOffset leaseExpiresAtUtc, DateTimeOffset now)
    {
        Require(Status == ProcessingJobStatus.Pending, "Only pending jobs can be claimed.");
        Require(AvailableAtUtc <= now, "The job is not yet available.");
        Require(AttemptCount < MaximumAttempts, "The job has no attempts left.");
        Require(leaseExpiresAtUtc > now, "A lease must expire in the future.");
        Status = ProcessingJobStatus.Processing;
        Stage = ProcessingStage.Validating;
        AttemptCount++;
        StartedAtUtc ??= now;
        LastAttemptAtUtc = now;
        LeaseToken = leaseToken;
        LeaseExpiresAtUtc = leaseExpiresAtUtc;
        WorkerIdentifier = Truncate(workerIdentifier, WorkerIdentifierMaxLength);
        UpdatedAtUtc = now;
    }

    public void AdvanceTo(ProcessingStage stage, Guid leaseToken, DateTimeOffset now)
    {
        RequireLease(leaseToken, now);
        Require(stage > Stage && stage != ProcessingStage.Completed, "Stages only move forward; completion uses Complete().");
        Stage = stage;
        UpdatedAtUtc = now;
    }

    /// <summary>Processing → Completed, linking the published result.</summary>
    public void Complete(Guid resultId, Guid leaseToken, DateTimeOffset now)
    {
        RequireLease(leaseToken, now);
        Status = ProcessingJobStatus.Completed;
        Stage = ProcessingStage.Completed;
        ResultId = resultId;
        FailureCode = null;
        SafeFailureMessage = null;
        Finish(now);
    }

    /// <summary>Processing → RequiresOcr. Not retried automatically: the file itself has no extractable text.</summary>
    public void RequireOcr(string safeMessage, Guid leaseToken, DateTimeOffset now)
    {
        RequireLease(leaseToken, now);
        Status = ProcessingJobStatus.RequiresOcr;
        FailureCode = ProcessingFailureCode.RequiresOcr;
        SafeFailureMessage = Truncate(safeMessage, FailureMessageMaxLength);
        Finish(now);
    }

    /// <summary>
    /// Processing → Pending (retryable failure with attempts left; available again at <paramref name="retryAtUtc"/>)
    /// or Processing → Failed (permanent failure or attempts exhausted).
    /// </summary>
    public void Fail(ProcessingFailureCode code, string safeMessage, DateTimeOffset retryAtUtc, Guid leaseToken, DateTimeOffset now)
    {
        RequireLease(leaseToken, now);
        FailureCode = code;
        SafeFailureMessage = Truncate(safeMessage, FailureMessageMaxLength);
        if (ProcessingFailures.IsRetryable(code) && AttemptCount < MaximumAttempts)
        {
            ReturnToQueue(retryAtUtc, now);
            return;
        }

        Status = ProcessingJobStatus.Failed;
        Finish(now);
    }

    /// <summary>Pending → Cancelled. Running jobs cannot be cancelled (see processing-job-queue.md).</summary>
    public void Cancel(DateTimeOffset now)
    {
        Require(Status == ProcessingJobStatus.Pending, "Only pending jobs can be cancelled.");
        Status = ProcessingJobStatus.Cancelled;
        Stage = ProcessingStage.Waiting;
        FailureCode = null;
        SafeFailureMessage = "Cancelled by an administrator before processing started.";
        Finish(now);
    }

    /// <summary>
    /// Crash recovery for a Processing job whose lease expired (worker stopped or lost): back to Pending when
    /// attempts remain, otherwise Failed with <see cref="ProcessingFailureCode.ProcessingInterrupted"/>.
    /// </summary>
    public void RecoverAbandoned(DateTimeOffset retryAtUtc, DateTimeOffset now)
    {
        Require(Status == ProcessingJobStatus.Processing && LeaseExpiresAtUtc <= now, "Only processing jobs with an expired lease can be recovered.");
        FailureCode = ProcessingFailureCode.ProcessingInterrupted;
        SafeFailureMessage = "Processing was interrupted (the worker stopped or lost its lease).";
        if (AttemptCount < MaximumAttempts)
        {
            ReturnToQueue(retryAtUtc, now);
            return;
        }

        Status = ProcessingJobStatus.Failed;
        Finish(now);
    }

    private void ReturnToQueue(DateTimeOffset availableAtUtc, DateTimeOffset now)
    {
        Status = ProcessingJobStatus.Pending;
        Stage = ProcessingStage.Waiting;
        AvailableAtUtc = availableAtUtc < now ? now : availableAtUtc;
        LeaseToken = null;
        LeaseExpiresAtUtc = null;
        WorkerIdentifier = null;
        UpdatedAtUtc = now;
    }

    private void Finish(DateTimeOffset now)
    {
        CompletedAtUtc = now;
        LeaseToken = null;
        LeaseExpiresAtUtc = null;
        UpdatedAtUtc = now;
    }

    private void RequireLease(Guid leaseToken, DateTimeOffset now) =>
        Require(HoldsLease(leaseToken, now), "The processing lease is not held (expired, recovered or claimed by another worker).");

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidProcessingTransitionException(message);
        }
    }

    private static string? Truncate(string? value, int max) =>
        value is null ? null : value.Length <= max ? value : value[..max];
}

public sealed class InvalidProcessingTransitionException(string message) : InvalidOperationException(message);

/// <summary>
/// One published processing generation for a document version: extraction summary plus the content blocks and
/// chunks below it. At most one result per version is <see cref="IsActive"/>; publishing a new generation
/// deactivates the previous one in the same transaction, so readers never see a mix of generations.
/// </summary>
public sealed class DocumentProcessingResult
{
    private DocumentProcessingResult() { }

    public DocumentProcessingResult(Guid documentId, Guid documentVersionId, Guid jobId, int generation, string pipelineVersion,
        string extractionEngine, string extractionEngineVersion, int? pageCount, int characterCount, int estimatedTokenCount,
        int contentBlockCount, int chunkCount, string[] warnings, int[] pagesRequiringOcr, DateTimeOffset now,
        DetectedDocumentMetadata? metadata = null, OcrSummary? ocr = null)
    {
        Id = Guid.NewGuid();
        DocumentId = documentId;
        DocumentVersionId = documentVersionId;
        JobId = jobId;
        Generation = generation;
        PipelineVersion = pipelineVersion;
        ExtractionEngine = extractionEngine;
        ExtractionEngineVersion = extractionEngineVersion;
        PageCount = pageCount;
        CharacterCount = characterCount;
        EstimatedTokenCount = estimatedTokenCount;
        ContentBlockCount = contentBlockCount;
        ChunkCount = chunkCount;
        Warnings = warnings;
        PagesRequiringOcr = pagesRequiringOcr;
        DetectedTitle = Truncate(metadata?.Title, DetectedDocumentMetadata.TitleMaxLength);
        DeclaredIdentifier = Truncate(metadata?.DeclaredIdentifier, DetectedDocumentMetadata.IdentifierMaxLength);
        DeclaredVersion = Truncate(metadata?.DeclaredVersion, DetectedDocumentMetadata.VersionMaxLength);
        OcrStatus = ocr?.Status ?? OcrStatus.NotRequired;
        OcrPages = ocr?.Pages ?? [];
        OcrMeanConfidence = ocr?.MeanConfidence;
        OcrEngine = Truncate(ocr?.Engine, OcrSummary.EngineMaxLength);
        OcrMilliseconds = ocr?.Milliseconds;
        IsActive = true;
        CreatedAtUtc = now;
    }

    public Guid Id { get; private set; }
    public Guid DocumentId { get; private set; }
    public Guid DocumentVersionId { get; private set; }
    public Guid JobId { get; private set; }
    public int Generation { get; private set; }
    public string PipelineVersion { get; private set; } = string.Empty;
    public string ExtractionEngine { get; private set; } = string.Empty;
    public string ExtractionEngineVersion { get; private set; } = string.Empty;
    public int? PageCount { get; private set; }
    public int CharacterCount { get; private set; }
    public int EstimatedTokenCount { get; private set; }
    public int ContentBlockCount { get; private set; }
    public int ChunkCount { get; private set; }
    public string[] Warnings { get; private set; } = [];
    /// <summary>Pages detected as images or images of text (pipeline 2.3+), whether or not OCR later recognized them.</summary>
    public int[] PagesRequiringOcr { get; private set; } = [];

    /// <summary>OCR outcome (pipeline 3.0+); NotRequired for earlier results.</summary>
    public OcrStatus OcrStatus { get; private set; }

    /// <summary>Pages whose text in this result comes (partly) from OCR.</summary>
    public int[] OcrPages { get; private set; } = [];

    /// <summary>Mean word confidence (0–100) of the OCR text that was kept; an indicator, not a guarantee of correctness.</summary>
    public double? OcrMeanConfidence { get; private set; }

    public string? OcrEngine { get; private set; }
    public int? OcrMilliseconds { get; private set; }

    /// <summary>Title detected in the document text (Title style or title typography); null when not detected and for pipeline 1.0 results.</summary>
    public string? DetectedTitle { get; private set; }

    /// <summary>Policy/document identifier <em>declared inside the document</em> (e.g. "Policy ID: POL-7"), when found reliably.</summary>
    public string? DeclaredIdentifier { get; private set; }

    /// <summary>
    /// Version number <em>declared inside the document</em> (e.g. "Version: 2.0"). Distinct from the system-managed
    /// <c>DocumentVersions.VersionNumber</c>, which is the authoritative version for retrieval and citations.
    /// </summary>
    public string? DeclaredVersion { get; private set; }

    public bool IsActive { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset? SupersededAtUtc { get; private set; }

    public void Supersede(DateTimeOffset now)
    {
        IsActive = false;
        SupersededAtUtc = now;
    }

    private static string? Truncate(string? value, int max) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Length <= max ? value : value[..max];
}

/// <summary>OCR facts recorded on a processing result.</summary>
public sealed record OcrSummary(OcrStatus Status, int[] Pages, double? MeanConfidence, string? Engine, int? Milliseconds)
{
    public const int EngineMaxLength = 100;

    public static OcrSummary NotRequired { get; } = new(OcrStatus.NotRequired, [], null, null, null);
}

/// <summary>Document-level facts found in the extracted text. Every value is optional and only set when detected reliably.</summary>
public sealed record DetectedDocumentMetadata(string? Title, string? DeclaredIdentifier, string? DeclaredVersion)
{
    public const int TitleMaxLength = 300;
    public const int IdentifierMaxLength = 100;
    public const int VersionMaxLength = 50;
}

/// <summary>
/// A normalized structural unit (heading, paragraph, list item, table row) in reading order. Offsets are
/// zero-based UTF-16 positions in the result's <em>normalized document text</em>: all block texts of the result,
/// in <see cref="BlockIndex"/> order, joined with "\n\n" (see document-processing-pipeline.md). They are not
/// byte offsets into the original file.
/// </summary>
public sealed class ExtractedContentBlock
{
    private ExtractedContentBlock() { }

    public ExtractedContentBlock(Guid resultId, int blockIndex, ContentBlockType blockType, string text, int? pageNumber,
        int? headingLevel, string? sectionHeading, string[] headingPath, int? paragraphIndex, int? tableIndex, int? rowIndex,
        int startOffset, int endOffset, bool isTableHeader = false, double? ocrConfidence = null)
    {
        Id = Guid.NewGuid();
        ResultId = resultId;
        BlockIndex = blockIndex;
        OcrConfidence = ocrConfidence;
        IsTableHeader = isTableHeader;
        BlockType = blockType;
        Text = text;
        PageNumber = pageNumber;
        HeadingLevel = headingLevel;
        SectionHeading = sectionHeading;
        HeadingPath = headingPath;
        ParagraphIndex = paragraphIndex;
        TableIndex = tableIndex;
        RowIndex = rowIndex;
        StartOffset = startOffset;
        EndOffset = endOffset;
    }

    public Guid Id { get; private set; }
    public Guid ResultId { get; private set; }
    public int BlockIndex { get; private set; }
    public ContentBlockType BlockType { get; private set; }
    public string Text { get; private set; } = string.Empty;
    public int? PageNumber { get; private set; }
    public int? HeadingLevel { get; private set; }
    public string? SectionHeading { get; private set; }
    public string[] HeadingPath { get; private set; } = [];
    public int? ParagraphIndex { get; private set; }
    public int? TableIndex { get; private set; }
    public int? RowIndex { get; private set; }

    /// <summary>True for a table row holding column headers (Word's "repeat header row" flag, otherwise the first row).</summary>
    public bool IsTableHeader { get; private set; }

    /// <summary>Mean OCR word confidence (0–100) when the block was recognized by OCR; null for text read from the file.</summary>
    public double? OcrConfidence { get; private set; }

    public int StartOffset { get; private set; }
    public int EndOffset { get; private set; }
}

/// <summary>
/// Citation-ready retrieval unit. <see cref="Text"/> is exactly the normalized document text between
/// <see cref="StartOffset"/> and <see cref="EndOffset"/> and covers blocks <see cref="FirstBlockIndex"/> to
/// <see cref="LastBlockIndex"/>, so every chunk can be verified against the stored blocks and version.
/// </summary>
public sealed class DocumentChunk
{
    private DocumentChunk() { }

    public DocumentChunk(Guid resultId, Guid documentId, Guid documentVersionId, int generation, int chunkIndex, string text,
        int estimatedTokenCount, string? sectionHeading, string[] headingPath, int? startPage, int? endPage,
        int firstBlockIndex, int lastBlockIndex, int? firstParagraphIndex, int? lastParagraphIndex,
        int startOffset, int endOffset, string contentHash, string pipelineVersion, DateTimeOffset now,
        ChunkStructure? structure = null, double? ocrConfidence = null)
    {
        OcrConfidence = ocrConfidence;
        Id = Guid.NewGuid();
        ResultId = resultId;
        DocumentId = documentId;
        Structure = structure;
        DocumentVersionId = documentVersionId;
        Generation = generation;
        ChunkIndex = chunkIndex;
        Text = text;
        // Unicode code points, the unit PostgreSQL's length() uses in CK_DocumentChunks_Text. string.Length counts
        // UTF-16 units and would count a supplementary-plane character (e.g. mathematical italic letters in formulae)
        // twice, so such chunks were rejected. Offsets (StartOffset/EndOffset) stay UTF-16 indexes into the text.
        CharacterCount = text.EnumerateRunes().Count();
        EstimatedTokenCount = estimatedTokenCount;
        SectionHeading = sectionHeading;
        HeadingPath = headingPath;
        StartPage = startPage;
        EndPage = endPage;
        FirstBlockIndex = firstBlockIndex;
        LastBlockIndex = lastBlockIndex;
        FirstParagraphIndex = firstParagraphIndex;
        LastParagraphIndex = lastParagraphIndex;
        StartOffset = startOffset;
        EndOffset = endOffset;
        ContentHash = contentHash;
        PipelineVersion = pipelineVersion;
        CreatedAtUtc = now;
    }

    public Guid Id { get; private set; }
    public Guid ResultId { get; private set; }
    public Guid DocumentId { get; private set; }
    public Guid DocumentVersionId { get; private set; }
    public int Generation { get; private set; }
    public int ChunkIndex { get; private set; }
    public string Text { get; private set; } = string.Empty;
    public int CharacterCount { get; private set; }
    public int EstimatedTokenCount { get; private set; }
    public string? SectionHeading { get; private set; }
    public string[] HeadingPath { get; private set; } = [];
    public int? StartPage { get; private set; }
    public int? EndPage { get; private set; }
    public int FirstBlockIndex { get; private set; }
    public int LastBlockIndex { get; private set; }
    public int? FirstParagraphIndex { get; private set; }
    public int? LastParagraphIndex { get; private set; }
    public int StartOffset { get; private set; }
    public int EndOffset { get; private set; }
    public string ContentHash { get; private set; } = string.Empty;
    public string PipelineVersion { get; private set; } = string.Empty;

    /// <summary>
    /// Lowest OCR confidence (0–100) of the OCR-recognized blocks the chunk contains; null when all its text was read
    /// from the file. OCR text may contain recognition errors, so citations of such chunks are labelled.
    /// </summary>
    public double? OcrConfidence { get; private set; }

    public bool IsOcrDerived => OcrConfidence is not null;

    /// <summary>
    /// Every section and table the chunk covers, with exact offsets (pipeline 2.0 and later). Null for chunks
    /// produced by pipeline 1.0, which recorded only <see cref="SectionHeading"/> and <see cref="HeadingPath"/>.
    /// </summary>
    public ChunkStructure? Structure { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }
}

/// <summary>
/// Structural citation metadata of one chunk. A chunk can span several sections; each covered section is listed in
/// reading order with the exact part of the chunk that belongs to it, so an answer can cite the specific section
/// that supports it instead of the whole chunk. All offsets are positions in the result's normalized text.
/// </summary>
/// <param name="ContentStartOffset">
/// Where the chunk's own content starts. Text between the chunk's StartOffset and this offset is overlap repeated
/// from the previous chunk for context (it is cited from the previous chunk).
/// </param>
/// <param name="PrimarySectionIndex">Index in <paramref name="Sections"/> of the section with the most new content (the chunk's SectionHeading).</param>
public sealed record ChunkStructure(
    int ContentStartOffset,
    int PrimarySectionIndex,
    IReadOnlyList<ChunkSection> Sections,
    IReadOnlyList<ChunkTable> Tables);

/// <summary>The part of one section that a chunk covers.</summary>
/// <param name="HeadingPath">Heading ancestry including the section's own heading; empty before the first heading.</param>
/// <param name="HeadingBlockIndex">Block index of the section heading; null for text before the first heading.</param>
/// <param name="SectionEndBlockIndex">
/// Exclusive end of the whole section including its subsections. Blocks [HeadingBlockIndex, SectionEndBlockIndex)
/// are the parent context for parent-child retrieval, so section text is never stored twice.
/// </param>
/// <param name="SectionEstimatedTokens">Estimated size of that whole section, so callers can decide whether to expand to it.</param>
/// <param name="IsFrontMatter">Content under the document title only (title, metadata) before the first section.</param>
/// <param name="IsOverlapOnly">The section appears in this chunk only through the overlap copied from the previous chunk.</param>
public sealed record ChunkSection(
    IReadOnlyList<string> HeadingPath,
    int? HeadingLevel,
    int? HeadingBlockIndex,
    int SectionEndBlockIndex,
    int SectionEstimatedTokens,
    int FirstBlockIndex,
    int LastBlockIndex,
    int StartOffset,
    int EndOffset,
    int? StartPage,
    int? EndPage,
    int? FirstParagraphIndex,
    int? LastParagraphIndex,
    int EstimatedTokens,
    bool IsFrontMatter,
    bool IsOverlapOnly)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Heading => HeadingPath.Count == 0 ? null : HeadingPath[^1];
}

/// <summary>Rows of one table covered by a chunk, with the table's column headers (which may sit in an earlier chunk).</summary>
public sealed record ChunkTable(
    int TableIndex,
    int FirstRowIndex,
    int LastRowIndex,
    int? HeaderRowIndex,
    string? HeaderText,
    bool HeaderInChunk);
