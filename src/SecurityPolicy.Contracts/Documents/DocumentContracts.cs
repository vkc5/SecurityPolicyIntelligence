using System.ComponentModel.DataAnnotations;

namespace SecurityPolicy.Contracts.Documents;

public static class DocumentValues
{
    public static readonly IReadOnlyList<string> Classifications = ["Public", "Internal", "Confidential", "Restricted"];
    public static readonly IReadOnlyList<string> Statuses = ["Active", "Archived"];
    public static readonly IReadOnlyList<string> GrantLevels = ["View", "Download"];
    public static readonly IReadOnlyList<string> PrincipalTypes = ["User", "Role"];

    /// <summary>Alternative identifiers typed in one field: one per line or separated by semicolons; blanks removed.</summary>
    public static IReadOnlyList<string> SplitIdentifiers(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? []
            : text.Split(['\n', '\r', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

public sealed record CategoryResponse(
    Guid Id, string Name, string? Description, int DocumentCount,
    DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc);

public sealed record CategoryRequest(
    [Required, StringLength(100)] string Name,
    [StringLength(500)] string? Description);

/// <summary>What deleting a category would remove. Allowed only when every document in it is archived.</summary>
/// <param name="ArchivedDocuments">Archived documents that would be permanently deleted together with the category.</param>
/// <param name="BlockedReason">Why deletion is not possible now (active documents, processing or indexing in progress); null when allowed.</param>
public sealed record CategoryDeletionImpactResponse(
    Guid CategoryId,
    string Name,
    bool CanDelete,
    string? BlockedReason,
    int ActiveDocuments,
    int ArchivedDocuments,
    int Versions,
    int AnswersRemoved,
    IReadOnlyList<string> ArchivedDocumentTitles);

/// <summary>Deletes a category and permanently deletes its archived documents; <see cref="ConfirmName"/> must equal the category name exactly.</summary>
public sealed record DeleteCategoryRequest(string ConfirmName);

public sealed record CategoryDeletedResponse(Guid CategoryId, int DocumentsDeleted, int AnswersRemoved, int FilesNotDeleted);

public sealed record DocumentSummaryResponse(
    Guid Id,
    string Title,
    string? Description,
    Guid CategoryId,
    string CategoryName,
    string Classification,
    string Status,
    int? CurrentVersionNumber,
    string? CurrentFileName,
    long? CurrentFileSizeBytes,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    string AccessLevel,
    string? ProcessingStatus = null,
    string? PublicationIdentifier = null);

public sealed record DocumentVersionResponse(
    Guid Id,
    int VersionNumber,
    string OriginalFileName,
    string ContentType,
    long FileSizeBytes,
    string Sha256,
    string UploadedByName,
    DateTimeOffset UploadedAtUtc,
    string? ChangeNote,
    bool IsCurrent,
    string MalwareScanStatus = "NotScanned");

public sealed record DocumentDetailsResponse(
    Guid Id,
    string Title,
    string? Description,
    Guid CategoryId,
    string CategoryName,
    string Classification,
    string Status,
    Guid OwnerUserId,
    string OwnerName,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? ArchivedAtUtc,
    string AccessLevel,
    bool CanDownload,
    bool CanManage,
    DocumentVersionResponse? CurrentVersion,
    IReadOnlyList<DocumentVersionResponse> Versions,
    string? PublicationIdentifier = null,
    IReadOnlyList<string>? AlternativeIdentifiers = null,
    bool IsBookmarked = false);

/// <param name="PublicationIdentifier">The publication's own identifier (e.g. "NIST SP 800-61 Rev. 3"); null clears it.</param>
/// <param name="AlternativeIdentifiers">Other names of the publication (at most 10, each at most 100 characters); null clears them.</param>
public sealed record UpdateDocumentRequest(
    [Required, StringLength(200)] string Title,
    [StringLength(2000)] string? Description,
    [Required] Guid CategoryId,
    [Required, StringLength(20)] string Classification,
    [StringLength(100)] string? PublicationIdentifier = null,
    [MaxLength(10)] IReadOnlyList<string>? AlternativeIdentifiers = null);

public sealed record DocumentPermissionResponse(
    Guid Id,
    string PrincipalType,
    Guid PrincipalId,
    string PrincipalName,
    string? PrincipalEmail,
    string AccessLevel,
    DateTimeOffset GrantedAtUtc,
    string GrantedByName);

public sealed record DocumentPermissionsResponse(
    Guid DocumentId,
    string Title,
    string Classification,
    string Status,
    string DefaultAccessRule,
    bool RoleGrantsApply,
    IReadOnlyList<DocumentPermissionResponse> Grants);

public sealed record GrantPermissionRequest(
    [Required, StringLength(10)] string PrincipalType,
    [Required] Guid PrincipalId,
    [Required, StringLength(10)] string AccessLevel);

/// <summary>What a permanent deletion would remove (shown before the administrator confirms).</summary>
/// <param name="BlockedReason">Why deletion is not possible now (not archived, processing or indexing in progress); null when allowed.</param>
public sealed record DocumentDeletionImpactResponse(
    Guid DocumentId,
    string Title,
    string Status,
    bool CanDelete,
    string? BlockedReason,
    int Versions,
    int Chunks,
    int Vectors,
    int Permissions,
    int AnswersRemoved,
    int ConversationsAffected);

/// <summary>Permanent deletion of an archived document; <see cref="ConfirmTitle"/> must equal the document title exactly.</summary>
public sealed record DeleteDocumentRequest(string ConfirmTitle);

/// <param name="FilesNotDeleted">Stored files that could not be removed (left on disk and logged by identifier).</param>
public sealed record DocumentDeletedResponse(Guid DocumentId, int VersionsDeleted, int AnswersRemoved, int FilesDeleted, int FilesNotDeleted);
