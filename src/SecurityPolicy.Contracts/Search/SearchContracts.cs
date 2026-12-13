namespace SecurityPolicy.Contracts.Search;

/// <summary>A highlighted range inside <see cref="SearchSnippetResponse.Text"/> (character offsets).</summary>
public sealed record SearchHighlightResponse(int Start, int Length);

/// <param name="Location">Page and section of the passage, when known.</param>
public sealed record SearchSnippetResponse(string Text, IReadOnlyList<SearchHighlightResponse> Highlights, string? Location);

/// <param name="MatchedOn">content, metadata, content+metadata, or filters (no search words).</param>
/// <param name="ProcessingStatus">Administrators only (null for others).</param>
public sealed record SearchResultResponse(
    Guid DocumentId,
    string Title,
    string CategoryName,
    string Classification,
    string Status,
    string? PublicationIdentifier,
    string? Format,
    int? CurrentVersionNumber,
    DateTimeOffset UpdatedAtUtc,
    string MatchedOn,
    SearchSnippetResponse? Snippet,
    string? ProcessingStatus);

/// <summary>
/// Results are ordered by relevance, but no score is returned: similarity values are not confidence and are not shown.
/// Counts and results only ever include documents the caller can read.
/// </summary>
public sealed record SearchResponse(
    IReadOnlyList<SearchResultResponse> Items,
    int Page,
    int PageSize,
    int TotalCount,
    string RequestedMode,
    string ModeUsed,
    string? Notice,
    bool SemanticAvailable)
{
    public int TotalPages => PageSize <= 0 ? 0 : (int)Math.Ceiling(TotalCount / (double)PageSize);
}
