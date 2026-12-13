namespace SecurityPolicy.Contracts.Documents;

/// <summary>One side of a comparison (a version of the same document).</summary>
/// <param name="Available">False when the version has no extracted text (not processed, failed, or nothing extractable).</param>
public sealed record ComparedVersionResponse(
    Guid VersionId,
    int VersionNumber,
    string FileName,
    DateTimeOffset UploadedAtUtc,
    bool IsCurrent,
    bool Available,
    string? UnavailableReason,
    string? PipelineVersion,
    string? OcrStatus,
    double? OcrMeanConfidence,
    int BlockCount,
    int WordCount);

public sealed record ComparisonStatisticsResponse(int Unchanged, int Added, int Removed, int Modified, int WordsAdded, int WordsRemoved)
{
    public int Changes => Added + Removed + Modified;
}

public sealed record DiffSegmentResponse(string Kind, string Text);

/// <param name="Kind">Unchanged, Added, Removed, Modified or Skipped (unchanged blocks hidden in "changes only" mode).</param>
/// <param name="ChangeNumber">1-based number of the change (null for unchanged and skipped rows).</param>
public sealed record ComparisonRowResponse(
    string Kind,
    int? ChangeNumber,
    string? OldText,
    string? NewText,
    string? OldLocation,
    string? NewLocation,
    IReadOnlyList<DiffSegmentResponse>? Segments,
    int SkippedCount = 0);

public sealed record VersionComparisonResponse(
    Guid DocumentId,
    string DocumentTitle,
    ComparedVersionResponse From,
    ComparedVersionResponse To,
    bool Comparable,
    bool Identical,
    bool Approximate,
    ComparisonStatisticsResponse? Statistics,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<ComparisonRowResponse> Rows,
    bool ChangesOnly,
    int Page,
    int PageSize,
    int TotalRows,
    int? FirstChangeOnPage,
    int? LastChangeOnPage,
    bool AiSummaryAvailable)
{
    public int TotalPages => PageSize <= 0 ? 0 : Math.Max(1, (int)Math.Ceiling(TotalRows / (double)PageSize));
}

/// <param name="Changes">Change numbers the statement is based on (validated against the comparison).</param>
public sealed record ChangeSummaryItemResponse(string Text, IReadOnlyList<int> Changes);

/// <summary>
/// AI-generated, therefore possibly wrong. Based only on the changes of the two compared versions; never stored and
/// never used by the assistant. Statements without a valid change reference are removed.
/// </summary>
public sealed record ChangeSummaryResponse(
    IReadOnlyList<ChangeSummaryItemResponse> Items,
    int ChangesIncluded,
    int ChangesTotal,
    string Model,
    string Notice);
