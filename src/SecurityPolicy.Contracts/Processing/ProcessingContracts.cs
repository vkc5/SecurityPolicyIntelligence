using System.ComponentModel.DataAnnotations;
using SecurityPolicy.Contracts.Common;

namespace SecurityPolicy.Contracts.Processing;

public static class ProcessingValues
{
    /// <summary>Version-level processing states (the latest job's status, or NotScheduled).</summary>
    public static readonly IReadOnlyList<string> Statuses =
        ["NotScheduled", "Pending", "Processing", "Completed", "Failed", "RequiresOcr", "Cancelled"];

    public static readonly IReadOnlyList<string> FileTypes = ["PDF", "DOCX"];
    public static readonly IReadOnlyList<string> Scopes = ["current", "all"];
}

/// <summary>Live counts by version-level processing state. Archived documents are included in totals.</summary>
public sealed record ProcessingSummaryResponse(
    int TotalVersions,
    int CurrentVersions,
    int NotScheduled,
    int Pending,
    int Processing,
    int Completed,
    int Failed,
    int RequiresOcr,
    int Cancelled,
    int EligibleForBackfill,
    int ActiveChunks,
    bool WorkerEnabled,
    string PipelineVersion,
    int OutdatedResults = 0);

/// <summary>One document version in the processing list. Never contains extracted text.</summary>
public sealed record ProcessingVersionRowResponse(
    Guid DocumentId,
    string DocumentTitle,
    string DocumentStatus,
    string CategoryName,
    Guid VersionId,
    int VersionNumber,
    bool IsCurrentVersion,
    string FileType,
    long FileSizeBytes,
    DateTimeOffset UploadedAtUtc,
    string Status,
    string? Stage,
    int Attempts,
    int? ChunkCount,
    int? ActiveGeneration,
    DateTimeOffset? LastProcessedAtUtc,
    Guid? LatestJobId,
    string? FailureCode,
    ProcessingActions Actions,
    string? ActivePipelineVersion = null,
    bool IsOutdated = false,
    string? TextCoverage = null,
    string? OcrStatus = null);

/// <summary>Which administrator actions are valid for a version right now (the API re-checks every action).</summary>
public sealed record ProcessingActions(bool CanSchedule, bool CanRetry, bool CanReprocess, bool CanCancel);

public sealed record ProcessingJobResponse(
    Guid Id,
    int Generation,
    string Trigger,
    string Status,
    string Stage,
    int AttemptCount,
    int MaximumAttempts,
    string PipelineVersion,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset AvailableAtUtc,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    DateTimeOffset? LastAttemptAtUtc,
    double? DurationSeconds,
    string? FailureCode,
    string? SafeFailureMessage,
    string? RequestedBy,
    Guid? ResultId);

public sealed record ProcessingResultResponse(
    Guid Id,
    Guid JobId,
    int Generation,
    bool IsActive,
    string ExtractionEngine,
    string ExtractionEngineVersion,
    string PipelineVersion,
    int? PageCount,
    int CharacterCount,
    int EstimatedTokenCount,
    int ContentBlockCount,
    int ChunkCount,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<int> PagesRequiringOcr,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? SupersededAtUtc,
    string? DetectedTitle = null,
    string? DeclaredIdentifier = null,
    string? DeclaredVersion = null,
    bool IsCurrentPipeline = true,
    string TextCoverage = "Full",
    string OcrStatus = "NotRequired",
    IReadOnlyList<int>? OcrPages = null,
    double? OcrMeanConfidence = null,
    string? OcrEngine = null,
    int? OcrMilliseconds = null);

public sealed record ProcessingVersionDetailsResponse(
    ProcessingVersionRowResponse Summary,
    string OriginalFileName,
    string ContentType,
    string Sha256,
    Guid? CurrentVersionId,
    int? CurrentVersionNumber,
    ProcessingJobResponse? LatestJob,
    ProcessingResultResponse? ActiveResult,
    IReadOnlyList<ProcessingJobResponse> History,
    IReadOnlyList<ProcessingResultResponse> Results);

/// <summary>Processing state of every version of one document (administrators).</summary>
public sealed record DocumentProcessingOverviewResponse(
    Guid DocumentId,
    IReadOnlyList<ProcessingVersionRowResponse> Versions);

public sealed record ContentBlockResponse(
    int BlockIndex,
    string BlockType,
    string Text,
    int? PageNumber,
    int? HeadingLevel,
    string? SectionHeading,
    IReadOnlyList<string> HeadingPath,
    int? ParagraphIndex,
    int? TableIndex,
    int? RowIndex,
    int StartOffset,
    int EndOffset,
    bool IsTableHeader = false);

public sealed record ChunkResponse(
    Guid Id,
    int ChunkIndex,
    string Text,
    int CharacterCount,
    int EstimatedTokenCount,
    string? SectionHeading,
    IReadOnlyList<string> HeadingPath,
    int? StartPage,
    int? EndPage,
    int FirstBlockIndex,
    int LastBlockIndex,
    int? FirstParagraphIndex,
    int? LastParagraphIndex,
    int StartOffset,
    int EndOffset,
    string ContentHash,
    int Generation,
    string PipelineVersion,
    string SourceReference,
    IReadOnlyList<ChunkSectionResponse>? Sections = null,
    IReadOnlyList<ChunkTableResponse>? Tables = null,
    int? ContentStartOffset = null,
    string? ContextHeader = null);

/// <summary>
/// One section covered by a chunk (pipeline 2.0+). Offsets are positions in the normalized text; blocks
/// [HeadingBlockIndex, SectionEndBlockIndex) are the whole section for parent-context retrieval.
/// </summary>
public sealed record ChunkSectionResponse(
    IReadOnlyList<string> HeadingPath,
    string? Heading,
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
    bool IsOverlapOnly,
    bool IsPrimary,
    string SourceReference);

/// <summary>Rows of one table covered by a chunk and the table's column headers.</summary>
public sealed record ChunkTableResponse(int TableIndex, int FirstRowIndex, int LastRowIndex, int? HeaderRowIndex, string? HeaderText, bool HeaderInChunk);

/// <summary>A bounded page of a result's blocks or chunks, with the version it belongs to.</summary>
public sealed record ProcessingContentPageResponse<T>(
    Guid DocumentId,
    string DocumentTitle,
    Guid VersionId,
    int VersionNumber,
    Guid ResultId,
    int Generation,
    bool IsActiveResult,
    PagedResponse<T> Page);

public sealed record TextPreviewResponse(
    Guid DocumentId,
    string DocumentTitle,
    Guid VersionId,
    int VersionNumber,
    Guid ResultId,
    int Generation,
    string Text,
    int TotalCharacters,
    bool Truncated);

/// <param name="ReprocessOutdated">
/// False: schedule versions that were never processed. True: reprocess versions whose latest completed processing
/// used an older pipeline version (an explicit administrator action; nothing is reprocessed automatically).
/// </param>
public sealed record BackfillRequest(
    [Range(1, 500)] int BatchSize = 50,
    bool CurrentVersionsOnly = true,
    bool ReprocessOutdated = false);

public sealed record BackfillPreviewResponse(int EligibleCurrentVersions, int EligibleAllVersions, int MaximumBatchSize,
    int OutdatedCurrentVersions = 0, int OutdatedAllVersions = 0, string? PipelineVersion = null);

public sealed record BackfillResponse(int Scheduled, int RemainingEligible, bool CurrentVersionsOnly, bool ReprocessOutdated = false);

/// <summary>
/// Employee-safe availability of a document's current version. Contains no diagnostics, counts or content.
/// Status: Indexed, Processing, NotIndexed or Unavailable.
/// </summary>
public sealed record DocumentAvailabilityResponse(Guid DocumentId, int? VersionNumber, string Status, string Message);
