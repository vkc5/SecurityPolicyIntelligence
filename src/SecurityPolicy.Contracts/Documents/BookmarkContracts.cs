namespace SecurityPolicy.Contracts.Documents;

/// <summary>A saved document the caller can still read (bookmarks of unreadable or archived documents are not returned).</summary>
public sealed record BookmarkResponse(
    Guid DocumentId,
    string Title,
    string CategoryName,
    string Classification,
    string? PublicationIdentifier,
    DateTimeOffset BookmarkedAtUtc,
    DateTimeOffset DocumentUpdatedAtUtc);
