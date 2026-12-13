namespace SecurityPolicy.Domain.Documents;

/// <summary>
/// Sensitivity of a document. It determines the default (no explicit grant) access rule:
/// Public and Internal are readable by every active account; Confidential requires a user or
/// role grant; Restricted requires an individual user grant. Administrators always have access.
/// </summary>
public enum DocumentClassification
{
    Public = 0,
    Internal = 1,
    Confidential = 2,
    Restricted = 3
}

public enum DocumentStatus
{
    Active = 0,
    Archived = 1
}

/// <summary>Ordered: a higher level includes every lower level.</summary>
public enum DocumentAccessLevel
{
    None = 0,
    View = 1,
    Download = 2,
    Manage = 3
}

public enum PermissionPrincipalType
{
    User = 0,
    Role = 1
}

public sealed class DocumentCategory
{
    public const int NameMaxLength = 100;
    public const int DescriptionMaxLength = 500;

    private DocumentCategory() { }

    public DocumentCategory(string name, string? description, DateTimeOffset now)
    {
        Id = Guid.NewGuid();
        CreatedAtUtc = now;
        Update(name, description, now);
    }

    public Guid Id { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public string NormalizedName { get; private set; } = string.Empty;
    public string? Description { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public void Update(string name, string? description, DateTimeOffset now)
    {
        Name = Text.Required(name, NameMaxLength, nameof(name));
        NormalizedName = Normalize(Name);
        Description = Text.Optional(description, DescriptionMaxLength, nameof(description));
        UpdatedAtUtc = now;
    }

    public static string Normalize(string name) => name.Trim().ToUpperInvariant();
}

public sealed class Document
{
    public const int TitleMaxLength = 200;
    public const int DescriptionMaxLength = 2000;
    public const int PublicationIdentifierMaxLength = 100;
    public const int MaximumAlternativeIdentifiers = 10;

    private readonly List<DocumentVersion> versions = [];
    private readonly List<DocumentPermission> permissions = [];

    private Document() { }

    public Document(string title, string? description, Guid categoryId, Guid ownerUserId,
        DocumentClassification classification, DateTimeOffset now)
    {
        Id = Guid.NewGuid();
        OwnerUserId = ownerUserId;
        Status = DocumentStatus.Active;
        CreatedAtUtc = now;
        UpdateMetadata(title, description, categoryId, classification, now);
    }

    public Guid Id { get; private set; }
    public string Title { get; private set; } = string.Empty;
    public string? Description { get; private set; }
    public Guid CategoryId { get; private set; }
    public DocumentCategory? Category { get; private set; }
    public Guid OwnerUserId { get; private set; }
    public DocumentClassification Classification { get; private set; }
    public DocumentStatus Status { get; private set; }
    public Guid? CurrentVersionId { get; private set; }
    public DocumentVersion? CurrentVersion { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }
    public DateTimeOffset? ArchivedAtUtc { get; private set; }

    /// <summary>
    /// The identifier the publication itself uses (e.g. "NIST SP 800-61 Rev. 3", "RFC 9325", "ECC-2:2024"), set by an
    /// administrator. Distinct from control identifiers inside the document, from <see cref="DocumentVersion.VersionNumber"/>
    /// (the system's version) and from identifiers detected in the text. Used to recognize the publication in questions.
    /// </summary>
    public string? PublicationIdentifier { get; private set; }

    /// <summary>Other names of the same publication (abbreviations, revision spellings), e.g. "SP 800-61r3", "CSF 2.0".</summary>
    public string[] AlternativeIdentifiers { get; private set; } = [];

    public IReadOnlyCollection<DocumentVersion> Versions => versions;
    public IReadOnlyCollection<DocumentPermission> Permissions => permissions;

    public void UpdateMetadata(string title, string? description, Guid categoryId,
        DocumentClassification classification, DateTimeOffset now)
    {
        if (categoryId == Guid.Empty)
        {
            throw new ArgumentException("A category is required.", nameof(categoryId));
        }

        if (!Enum.IsDefined(classification))
        {
            throw new ArgumentOutOfRangeException(nameof(classification));
        }

        Title = Text.Required(title, TitleMaxLength, nameof(title));
        Description = Text.Optional(description, DescriptionMaxLength, nameof(description));
        CategoryId = categoryId;
        Classification = classification;
        UpdatedAtUtc = now;
    }

    /// <summary>
    /// Sets the publication identifier and its alternatives (trimmed; blanks and case-insensitive duplicates removed;
    /// each at most <see cref="PublicationIdentifierMaxLength"/> characters, at most <see cref="MaximumAlternativeIdentifiers"/>).
    /// </summary>
    public void SetPublicationIdentifiers(string? identifier, IEnumerable<string>? alternatives, DateTimeOffset now)
    {
        string? primary = Text.Optional(identifier, PublicationIdentifierMaxLength, nameof(identifier));
        var unique = new List<string>();
        foreach (string? value in alternatives ?? [])
        {
            string? alternative = Text.Optional(value, PublicationIdentifierMaxLength, nameof(alternatives));
            if (alternative is not null && !string.Equals(alternative, primary, StringComparison.OrdinalIgnoreCase) &&
                !unique.Contains(alternative, StringComparer.OrdinalIgnoreCase))
            {
                unique.Add(alternative);
            }
        }

        if (unique.Count > MaximumAlternativeIdentifiers)
        {
            throw new ArgumentOutOfRangeException(nameof(alternatives), $"At most {MaximumAlternativeIdentifiers} alternative identifiers are allowed.");
        }

        if (primary is null && unique.Count > 0)
        {
            throw new ArgumentException("Enter the publication identifier before alternative identifiers.", nameof(identifier));
        }

        PublicationIdentifier = primary;
        AlternativeIdentifiers = [.. unique];
        UpdatedAtUtc = now;
    }

    /// <summary>Version numbers are assigned by the caller from the database maximum plus one.</summary>
    public DocumentVersion AddVersion(int versionNumber, string originalFileName, string storedFileIdentifier,
        string contentType, long fileSizeBytes, string sha256, Guid uploadedByUserId, string? changeNote, DateTimeOffset now)
    {
        EnsureActive();
        var version = new DocumentVersion(Id, versionNumber, originalFileName, storedFileIdentifier,
            contentType, fileSizeBytes, sha256, uploadedByUserId, changeNote, now);
        versions.Add(version);
        CurrentVersionId = version.Id;
        UpdatedAtUtc = now;
        return version;
    }

    public void Archive(DateTimeOffset now)
    {
        EnsureActive();
        Status = DocumentStatus.Archived;
        ArchivedAtUtc = now;
        UpdatedAtUtc = now;
    }

    /// <summary>Permanent deletion is allowed only for archived documents (archive first, then delete).</summary>
    public bool CanBeDeleted => Status == DocumentStatus.Archived;

    public void Restore(DateTimeOffset now)
    {
        if (Status != DocumentStatus.Archived)
        {
            throw new InvalidOperationException("Only archived documents can be restored.");
        }

        Status = DocumentStatus.Active;
        ArchivedAtUtc = null;
        UpdatedAtUtc = now;
    }

    public void Touch(DateTimeOffset now) => UpdatedAtUtc = now;

    private void EnsureActive()
    {
        if (Status == DocumentStatus.Archived)
        {
            throw new InvalidOperationException("Archived documents cannot be changed.");
        }
    }
}

/// <summary>Immutable record of one uploaded file. Versions are never overwritten or deleted.</summary>
public sealed class DocumentVersion
{
    public const int FileNameMaxLength = 200;
    public const int ChangeNoteMaxLength = 500;

    private DocumentVersion() { }

    internal DocumentVersion(Guid documentId, int versionNumber, string originalFileName, string storedFileIdentifier,
        string contentType, long fileSizeBytes, string sha256, Guid uploadedByUserId, string? changeNote, DateTimeOffset now)
    {
        if (versionNumber < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(versionNumber));
        }

        if (fileSizeBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(fileSizeBytes));
        }

        if (sha256.Length != 64 || !sha256.All(Uri.IsHexDigit))
        {
            throw new ArgumentException("A hexadecimal SHA-256 checksum is required.", nameof(sha256));
        }

        Id = Guid.NewGuid();
        DocumentId = documentId;
        VersionNumber = versionNumber;
        OriginalFileName = Text.Required(originalFileName, FileNameMaxLength, nameof(originalFileName));
        StoredFileIdentifier = Text.Required(storedFileIdentifier, 64, nameof(storedFileIdentifier));
        ContentType = Text.Required(contentType, 100, nameof(contentType));
        FileSizeBytes = fileSizeBytes;
        Sha256 = sha256.ToLowerInvariant();
        UploadedByUserId = uploadedByUserId;
        ChangeNote = Text.Optional(changeNote, ChangeNoteMaxLength, nameof(changeNote));
        UploadedAtUtc = now;
    }

    public Guid Id { get; private set; }
    public Guid DocumentId { get; private set; }
    public int VersionNumber { get; private set; }
    public string OriginalFileName { get; private set; } = string.Empty;
    public string StoredFileIdentifier { get; private set; } = string.Empty;
    public string ContentType { get; private set; } = string.Empty;
    public long FileSizeBytes { get; private set; }
    public string Sha256 { get; private set; } = string.Empty;
    public Guid UploadedByUserId { get; private set; }
    public string? ChangeNote { get; private set; }
    public DateTimeOffset UploadedAtUtc { get; private set; }

    /// <summary>
    /// Phase 5: outcome of the local malware scan at upload. Infected files are rejected before storage, so a stored
    /// version is either <see cref="MalwareScanStatus.Clean"/> or <see cref="MalwareScanStatus.NotScanned"/> (scanning
    /// disabled, or unavailable while fail-open is configured). Versions uploaded before Phase 5 are NotScanned.
    /// </summary>
    public MalwareScanStatus MalwareScanStatus { get; private set; } = MalwareScanStatus.NotScanned;
    public string? MalwareScanEngine { get; private set; }
    public DateTimeOffset? MalwareScannedAtUtc { get; private set; }

    public void RecordMalwareScan(MalwareScanStatus status, string? engine, DateTimeOffset? scannedAtUtc)
    {
        MalwareScanStatus = status;
        MalwareScanEngine = Text.Optional(engine, 100, nameof(engine));
        MalwareScannedAtUtc = status == MalwareScanStatus.Clean ? scannedAtUtc : null;
    }
}

public enum MalwareScanStatus
{
    /// <summary>No scan was performed (scanning disabled, scanner unavailable in fail-open mode, or uploaded before Phase 5).</summary>
    NotScanned = 0,

    /// <summary>The configured local scanner reported no detection. This is not a guarantee that the file is harmless.</summary>
    Clean = 1
}

/// <summary>
/// Phase 5: a user's saved document. A bookmark never grants access: every read filters bookmarks through the
/// document access policy, so bookmarks of archived, revoked or restricted documents are hidden (titles included).
/// Removed with the document by the permanent deletion service (and by the cascading foreign key).
/// </summary>
public sealed class DocumentBookmark
{
    private DocumentBookmark() { }

    public DocumentBookmark(Guid userId, Guid documentId, DateTimeOffset now)
    {
        Id = Guid.NewGuid();
        UserId = userId;
        DocumentId = documentId;
        CreatedAtUtc = now;
    }

    public Guid Id { get; private set; }
    public Guid UserId { get; private set; }
    public Guid DocumentId { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
}

/// <summary>An explicit grant to exactly one user or one role.</summary>
public sealed class DocumentPermission
{
    private DocumentPermission() { }

    private DocumentPermission(Guid documentId, PermissionPrincipalType principalType, Guid? userId, Guid? roleId,
        DocumentAccessLevel accessLevel, Guid grantedByUserId, DateTimeOffset now)
    {
        Id = Guid.NewGuid();
        DocumentId = documentId;
        PrincipalType = principalType;
        UserId = userId;
        RoleId = roleId;
        GrantedByUserId = grantedByUserId;
        GrantedAtUtc = now;
        SetAccessLevel(accessLevel, now);
    }

    public Guid Id { get; private set; }
    public Guid DocumentId { get; private set; }
    public PermissionPrincipalType PrincipalType { get; private set; }
    public Guid? UserId { get; private set; }
    public Guid? RoleId { get; private set; }
    public DocumentAccessLevel AccessLevel { get; private set; }
    public Guid GrantedByUserId { get; private set; }
    public DateTimeOffset GrantedAtUtc { get; private set; }

    public static DocumentPermission ForUser(Guid documentId, Guid userId, DocumentAccessLevel level, Guid grantedBy, DateTimeOffset now) =>
        new(documentId, PermissionPrincipalType.User, userId, null, level, grantedBy, now);

    public static DocumentPermission ForRole(Guid documentId, Guid roleId, DocumentAccessLevel level, Guid grantedBy, DateTimeOffset now) =>
        new(documentId, PermissionPrincipalType.Role, null, roleId, level, grantedBy, now);

    public void SetAccessLevel(DocumentAccessLevel level, DateTimeOffset now)
    {
        // Grants confer reading rights only; management stays with administrators.
        if (level is not (DocumentAccessLevel.View or DocumentAccessLevel.Download))
        {
            throw new ArgumentOutOfRangeException(nameof(level), "Grants may be View or Download.");
        }

        AccessLevel = level;
        GrantedAtUtc = now;
    }
}

internal static class Text
{
    public static string Required(string? value, int maxLength, string parameterName)
    {
        string trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            throw new ArgumentException("A value is required.", parameterName);
        }

        return Validate(trimmed, maxLength, parameterName);
    }

    public static string? Optional(string? value, int maxLength, string parameterName)
    {
        string trimmed = (value ?? string.Empty).Trim();
        return trimmed.Length == 0 ? null : Validate(trimmed, maxLength, parameterName);
    }

    private static string Validate(string value, int maxLength, string parameterName)
    {
        if (value.Length > maxLength)
        {
            throw new ArgumentOutOfRangeException(parameterName, $"Must be at most {maxLength} characters.");
        }

        if (value.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
        {
            throw new ArgumentException("Control characters are not allowed.", parameterName);
        }

        return value;
    }
}
