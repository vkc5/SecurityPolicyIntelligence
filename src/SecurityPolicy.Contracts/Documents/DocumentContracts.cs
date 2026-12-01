using System.ComponentModel.DataAnnotations;

namespace SecurityPolicy.Contracts.Documents;

public static class DocumentValues
{
    public static readonly IReadOnlyList<string> Classifications = ["Public", "Internal", "Confidential", "Restricted"];
    public static readonly IReadOnlyList<string> Statuses = ["Active", "Archived"];
    public static readonly IReadOnlyList<string> GrantLevels = ["View", "Download"];
    public static readonly IReadOnlyList<string> PrincipalTypes = ["User", "Role"];
}

public sealed record CategoryResponse(
    Guid Id, string Name, string? Description, int DocumentCount,
    DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc);

public sealed record CategoryRequest(
    [Required, StringLength(100)] string Name,
    [StringLength(500)] string? Description);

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
    string? ProcessingStatus = null);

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
    bool IsCurrent);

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
    IReadOnlyList<DocumentVersionResponse> Versions);

public sealed record UpdateDocumentRequest(
    [Required, StringLength(200)] string Title,
    [StringLength(2000)] string? Description,
    [Required] Guid CategoryId,
    [Required, StringLength(20)] string Classification);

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
