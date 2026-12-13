using System.Globalization;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Audit;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Application.Processing;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Documents;
using SecurityPolicy.Domain.Identity;
using SecurityPolicy.Domain.Processing;

namespace SecurityPolicy.Application.Documents;

public sealed record DocumentQuery(
    string? Search = null, Guid? CategoryId = null, string? Classification = null, string? Status = null,
    string? Sort = null, string? Direction = null, int? Page = null, int? PageSize = null);

public sealed record DocumentUpload(Stream Content, string? FileName, string? ContentType);

public sealed record CreateDocumentCommand(
    string Title, string? Description, Guid CategoryId, string Classification, string? ChangeNote, DocumentUpload File,
    string? PublicationIdentifier = null, IReadOnlyList<string>? AlternativeIdentifiers = null);

public sealed record DocumentDownload(Stream Content, string ContentType, string FileName, long Length, string Sha256);

public interface IDocumentService
{
    Task<PagedResponse<DocumentSummaryResponse>> ListAsync(DocumentQuery query, CancellationToken cancellationToken);
    Task<Result<DocumentDetailsResponse>> GetAsync(Guid id, CancellationToken cancellationToken);
    Task<Result<DocumentDetailsResponse>> CreateAsync(CreateDocumentCommand command, CancellationToken cancellationToken);
    Task<Result<DocumentDetailsResponse>> UpdateAsync(Guid id, UpdateDocumentRequest request, CancellationToken cancellationToken);
    Task<Result<DocumentDetailsResponse>> AddVersionAsync(Guid id, DocumentUpload file, string? changeNote, CancellationToken cancellationToken);
    Task<Result<DocumentDetailsResponse>> ArchiveAsync(Guid id, CancellationToken cancellationToken);
    Task<Result<DocumentDetailsResponse>> RestoreAsync(Guid id, CancellationToken cancellationToken);
    Task<Result<DocumentDownload>> OpenDownloadAsync(Guid id, Guid? versionId, CancellationToken cancellationToken);
    Task<Result<DocumentPermissionsResponse>> GetPermissionsAsync(Guid id, CancellationToken cancellationToken);
    Task<Result<DocumentPermissionsResponse>> GrantAsync(Guid id, GrantPermissionRequest request, CancellationToken cancellationToken);
    Task<Result<DocumentPermissionsResponse>> RevokeAsync(Guid id, Guid permissionId, CancellationToken cancellationToken);
}

internal sealed class DocumentService(
    IApplicationDbContext db,
    IAccessSubjectResolver subjects,
    IDocumentStorage storage,
    IAuditService audit,
    IOptions<DocumentOptions> options,
    IOptions<DocumentProcessingOptions> processingOptions,
    IProcessingSignal processingSignal,
    TimeProvider clock,
    ILogger<DocumentService> logger,
    Notifications.INotificationPublisher notifications,
    Security.IMalwareScanner scanner,
    IOptions<Security.MalwareScanningOptions> scanning) : IDocumentService
{
    private sealed class DocumentRow
    {
        public Document Document { get; init; } = null!;
        public string CategoryName { get; init; } = string.Empty;
        public int? VersionNumber { get; init; }
        public string? FileName { get; init; }
        public long? FileSize { get; init; }
    }

    public async Task<PagedResponse<DocumentSummaryResponse>> ListAsync(DocumentQuery query, CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        var (page, pageSize) = Paging.Normalize(query.Page, query.PageSize);
        IQueryable<Document> documents = DocumentAccessPolicy.FilterReadable(db.Documents.AsNoTracking(), subject);

        string? term = Paging.SearchTerm(query.Search);
        if (term is not null)
        {
            documents = documents.Where(d => d.Title.ToUpper().Contains(term) ||
                (d.Description != null && d.Description.ToUpper().Contains(term)) ||
                (d.PublicationIdentifier != null && d.PublicationIdentifier.ToUpper().Contains(term)) ||
                d.AlternativeIdentifiers.Any(a => a.ToUpper().Contains(term)) ||
                d.Category!.Name.ToUpper().Contains(term) ||
                (d.CurrentVersion != null && d.CurrentVersion.OriginalFileName.ToUpper().Contains(term)));
        }

        if (query.CategoryId is { } categoryId)
        {
            documents = documents.Where(d => d.CategoryId == categoryId);
        }

        if (TryParse(query.Classification, out DocumentClassification classification))
        {
            documents = documents.Where(d => d.Classification == classification);
        }

        if (subject.IsAdministrator && TryParse(query.Status, out DocumentStatus status))
        {
            documents = documents.Where(d => d.Status == status);
        }

        IQueryable<DocumentRow> rows = documents.Select(d => new DocumentRow
        {
            Document = d,
            CategoryName = d.Category!.Name,
            VersionNumber = d.CurrentVersion != null ? d.CurrentVersion.VersionNumber : null,
            FileName = d.CurrentVersion != null ? d.CurrentVersion.OriginalFileName : null,
            FileSize = d.CurrentVersion != null ? d.CurrentVersion.FileSizeBytes : null
        });

        bool desc = query.Sort is null ? true : Paging.IsDescending(query.Direction);
        rows = (query.Sort?.ToLowerInvariant()) switch
        {
            "title" => desc ? rows.OrderByDescending(r => r.Document.Title) : rows.OrderBy(r => r.Document.Title),
            "category" => desc ? rows.OrderByDescending(r => r.CategoryName).ThenBy(r => r.Document.Title) : rows.OrderBy(r => r.CategoryName).ThenBy(r => r.Document.Title),
            "classification" => desc ? rows.OrderByDescending(r => r.Document.Classification).ThenBy(r => r.Document.Title) : rows.OrderBy(r => r.Document.Classification).ThenBy(r => r.Document.Title),
            "created" => desc ? rows.OrderByDescending(r => r.Document.CreatedAtUtc) : rows.OrderBy(r => r.Document.CreatedAtUtc),
            _ => desc ? rows.OrderByDescending(r => r.Document.UpdatedAtUtc) : rows.OrderBy(r => r.Document.UpdatedAtUtc)
        };

        int total = await rows.CountAsync(cancellationToken);
        List<DocumentRow> items = await rows.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken);
        ILookup<Guid, DocumentPermission> grants = await RelevantGrantsAsync(items.Select(i => i.Document.Id).ToList(), subject, cancellationToken);
        // Administrators see the processing state of each current version; employees never receive diagnostics.
        Dictionary<Guid, string> processing = subject.IsAdministrator
            ? await CurrentProcessingStatusAsync(items.Where(i => i.Document.CurrentVersionId != null).Select(i => i.Document.CurrentVersionId!.Value).ToList(), cancellationToken)
            : [];
        return new PagedResponse<DocumentSummaryResponse>(items.Select(r => new DocumentSummaryResponse(
            r.Document.Id, r.Document.Title, r.Document.Description, r.Document.CategoryId, r.CategoryName,
            r.Document.Classification.ToString(), r.Document.Status.ToString(), r.VersionNumber, r.FileName, r.FileSize,
            r.Document.CreatedAtUtc, r.Document.UpdatedAtUtc,
            DocumentAccessPolicy.Evaluate(r.Document, grants[r.Document.Id], subject).ToString(),
            subject.IsAdministrator && r.Document.CurrentVersionId is { } current ? processing.GetValueOrDefault(current, "NotScheduled") : null,
            r.Document.PublicationIdentifier)).ToList(),
            page, pageSize, total);
    }

    public async Task<Result<DocumentDetailsResponse>> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        Document? document = await LoadAsync(id, cancellationToken);
        if (document is null)
        {
            return Errors.NotFound("document");
        }

        DocumentAccessLevel level = DocumentAccessPolicy.Evaluate(document, document.Permissions, subject);
        if (level == DocumentAccessLevel.None)
        {
            // Not distinguishable from a missing document: no existence disclosure (IDOR protection).
            await audit.RecordAsync(AuditActions.DocumentAccessDenied, AuditOutcome.Denied, "Document", id.ToString(),
                new Dictionary<string, string?> { ["operation"] = "view" }, cancellationToken: cancellationToken);
            return Errors.NotFound("document");
        }

        return await ToDetailsAsync(document, level, cancellationToken);
    }

    public async Task<Result<DocumentDetailsResponse>> CreateAsync(CreateDocumentCommand command, CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        if (!subject.IsAdministrator)
        {
            return Errors.Forbidden();
        }

        if (!TryParse(command.Classification, out DocumentClassification classification))
        {
            return Errors.Validation("Choose a valid classification.", "Classification");
        }

        if (!await db.DocumentCategories.AnyAsync(c => c.Id == command.CategoryId, cancellationToken))
        {
            return Errors.Validation("Choose an existing category.", "CategoryId");
        }

        Document document;
        try
        {
            document = new Document(command.Title, command.Description, command.CategoryId, subject.UserId, classification, clock.GetUtcNow());
            document.SetPublicationIdentifiers(command.PublicationIdentifier, command.AlternativeIdentifiers, clock.GetUtcNow());
        }
        catch (ArgumentException exception)
        {
            return FieldError(exception);
        }

        Result<(StagedFile File, FileValidationResult Validation, MalwareScanStatus Scan, string? Engine)> staged = await StageAsync(command.File, null, cancellationToken);
        if (!staged.Succeeded)
        {
            return staged.Error!;
        }

        // Document.CurrentVersionId and DocumentVersion.DocumentId reference each other, so the document row is
        // inserted first and the version (plus the current-version pointer) second, inside one transaction.
        DocumentVersion version;
        DocumentProcessingJob? job;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            db.Documents.Add(document);
            await db.SaveChangesAsync(cancellationToken);
            try
            {
                version = document.AddVersion(1, staged.Value.Validation.SafeFileName!, staged.Value.File.StoredFileIdentifier,
                    staged.Value.Validation.CanonicalContentType!, staged.Value.File.Length, staged.Value.File.Sha256,
                    subject.UserId, command.ChangeNote, clock.GetUtcNow());
                version.RecordMalwareScan(staged.Value.Scan, staged.Value.Engine, clock.GetUtcNow());
            }
            catch (ArgumentException exception)
            {
                await storage.DiscardAsync(staged.Value.File);
                return FieldError(exception);
            }

            job = ScheduleProcessing(document, version, ProcessingTrigger.Upload);
            Result persisted = await PersistWithFileAsync(staged.Value.File, cancellationToken);
            if (!persisted.Succeeded)
            {
                return persisted.Error!;
            }

            try
            {
                await transaction.CommitAsync(CancellationToken.None);
            }
            catch
            {
                await storage.DeleteAsync(staged.Value.File.StoredFileIdentifier);
                throw;
            }
        }

        await audit.RecordAsync(AuditActions.DocumentCreated, AuditOutcome.Success, "Document", document.Id.ToString(),
            new Dictionary<string, string?> { ["title"] = document.Title, ["classification"] = document.Classification.ToString() },
            cancellationToken: cancellationToken);
        await AuditVersionAsync(document, version, cancellationToken);
        await AuditScheduledAsync(document.Id, job, cancellationToken);
        await notifications.PublishDocumentAsync(document.Id, Domain.Notifications.NotificationType.DocumentAdded, subject.UserId, CancellationToken.None);
        return await GetAsync(document.Id, cancellationToken);
    }

    public async Task<Result<DocumentDetailsResponse>> UpdateAsync(Guid id, UpdateDocumentRequest request, CancellationToken cancellationToken)
    {
        Result<Document> loaded = await LoadForManagementAsync(id, cancellationToken);
        if (!loaded.Succeeded)
        {
            return loaded.Error!;
        }

        Document document = loaded.Value;
        if (document.Status == DocumentStatus.Archived)
        {
            return ArchivedError();
        }

        if (!TryParse(request.Classification, out DocumentClassification classification))
        {
            return Errors.Validation("Choose a valid classification.", "Classification");
        }

        if (!await db.DocumentCategories.AnyAsync(c => c.Id == request.CategoryId, cancellationToken))
        {
            return Errors.Validation("Choose an existing category.", "CategoryId");
        }

        var before = new
        {
            document.Title,
            document.CategoryId,
            document.Classification,
            document.Description,
            document.PublicationIdentifier,
            Alternatives = string.Join("\n", document.AlternativeIdentifiers)
        };
        try
        {
            document.UpdateMetadata(request.Title, request.Description, request.CategoryId, classification, clock.GetUtcNow());
            document.SetPublicationIdentifiers(request.PublicationIdentifier, request.AlternativeIdentifiers, clock.GetUtcNow());
        }
        catch (ArgumentException exception)
        {
            return FieldError(exception);
        }

        await db.SaveChangesAsync(cancellationToken);
        var changed = new List<string>();
        if (before.Title != document.Title) { changed.Add("title"); }
        if (before.Description != document.Description) { changed.Add("description"); }
        if (before.CategoryId != document.CategoryId) { changed.Add("category"); }
        if (before.Classification != document.Classification) { changed.Add("classification"); }
        if (before.PublicationIdentifier != document.PublicationIdentifier) { changed.Add("publicationIdentifier"); }
        if (before.Alternatives != string.Join("\n", document.AlternativeIdentifiers)) { changed.Add("alternativeIdentifiers"); }
        await audit.RecordAsync(AuditActions.DocumentUpdated, AuditOutcome.Success, "Document", id.ToString(),
            new Dictionary<string, string?>
            {
                ["changed"] = changed.Count == 0 ? "none" : string.Join(",", changed),
                ["classificationFrom"] = before.Classification.ToString(),
                ["classificationTo"] = document.Classification.ToString()
            }, cancellationToken: cancellationToken);
        if (changed.Count > 0)
        {
            await notifications.PublishDocumentAsync(id, Domain.Notifications.NotificationType.DocumentUpdated,
                (await subjects.ResolveAsync(cancellationToken)).UserId, CancellationToken.None);
        }

        return await GetAsync(id, cancellationToken);
    }

    public async Task<Result<DocumentDetailsResponse>> AddVersionAsync(Guid id, DocumentUpload file, string? changeNote, CancellationToken cancellationToken)
    {
        Result<Document> loaded = await LoadForManagementAsync(id, cancellationToken);
        if (!loaded.Succeeded)
        {
            return loaded.Error!;
        }

        Document document = loaded.Value;
        if (document.Status == DocumentStatus.Archived)
        {
            return ArchivedError();
        }

        Result<(StagedFile File, FileValidationResult Validation, MalwareScanStatus Scan, string? Engine)> staged = await StageAsync(file, id, cancellationToken);
        if (!staged.Succeeded)
        {
            return staged.Error!;
        }

        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        int next = (await db.DocumentVersions.Where(v => v.DocumentId == id).MaxAsync(v => (int?)v.VersionNumber, cancellationToken) ?? 0) + 1;
        DocumentVersion version;
        try
        {
            version = document.AddVersion(next, staged.Value.Validation.SafeFileName!, staged.Value.File.StoredFileIdentifier,
                staged.Value.Validation.CanonicalContentType!, staged.Value.File.Length, staged.Value.File.Sha256,
                subject.UserId, changeNote, clock.GetUtcNow());
            version.RecordMalwareScan(staged.Value.Scan, staged.Value.Engine, clock.GetUtcNow());
        }
        catch (ArgumentException exception)
        {
            await storage.DiscardAsync(staged.Value.File);
            return FieldError(exception);
        }

        db.DocumentVersions.Add(version);
        DocumentProcessingJob? job = ScheduleProcessing(document, version, ProcessingTrigger.NewVersion);
        Result persisted = await PersistWithFileAsync(staged.Value.File, cancellationToken);
        if (!persisted.Succeeded)
        {
            return persisted.Error!;
        }

        await AuditVersionAsync(document, version, cancellationToken);
        await AuditScheduledAsync(id, job, cancellationToken);
        await notifications.PublishDocumentAsync(id, Domain.Notifications.NotificationType.DocumentVersionAdded, subject.UserId, CancellationToken.None);
        return await GetAsync(id, cancellationToken);
    }

    public async Task<Result<DocumentDetailsResponse>> ArchiveAsync(Guid id, CancellationToken cancellationToken)
    {
        Result<Document> loaded = await LoadForManagementAsync(id, cancellationToken);
        if (!loaded.Succeeded)
        {
            return loaded.Error!;
        }

        if (loaded.Value.Status == DocumentStatus.Archived)
        {
            return await GetAsync(id, cancellationToken);
        }

        loaded.Value.Archive(clock.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(AuditActions.DocumentArchived, AuditOutcome.Success, "Document", id.ToString(),
            cancellationToken: cancellationToken);
        return await GetAsync(id, cancellationToken);
    }

    public async Task<Result<DocumentDetailsResponse>> RestoreAsync(Guid id, CancellationToken cancellationToken)
    {
        Result<Document> loaded = await LoadForManagementAsync(id, cancellationToken);
        if (!loaded.Succeeded)
        {
            return loaded.Error!;
        }

        if (loaded.Value.Status == DocumentStatus.Active)
        {
            return await GetAsync(id, cancellationToken);
        }

        loaded.Value.Restore(clock.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(AuditActions.DocumentRestored, AuditOutcome.Success, "Document", id.ToString(),
            cancellationToken: cancellationToken);
        return await GetAsync(id, cancellationToken);
    }

    public async Task<Result<DocumentDownload>> OpenDownloadAsync(Guid id, Guid? versionId, CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        Document? document = await LoadAsync(id, cancellationToken);
        DocumentAccessLevel level = document is null
            ? DocumentAccessLevel.None
            : DocumentAccessPolicy.Evaluate(document, document.Permissions, subject);

        if (level < DocumentAccessLevel.Download)
        {
            await audit.RecordAsync(AuditActions.DocumentAccessDenied, AuditOutcome.Denied, "Document", id.ToString(),
                new Dictionary<string, string?> { ["operation"] = "download", ["versionId"] = versionId?.ToString() },
                cancellationToken: cancellationToken);
            // Callers who may view the metadata learn that download is refused; others learn nothing.
            return level == DocumentAccessLevel.View
                ? Errors.Forbidden("Your access to this document is view-only. Ask an administrator for download access.")
                : Errors.NotFound("document");
        }

        DocumentVersion? version = versionId is { } requested
            ? document!.Versions.SingleOrDefault(v => v.Id == requested)
            : document!.Versions.SingleOrDefault(v => v.Id == document.CurrentVersionId);
        if (version is null)
        {
            return Errors.NotFound("document version");
        }

        Stream? verify = await storage.OpenReadAsync(version.StoredFileIdentifier, cancellationToken);
        if (verify is null)
        {
            logger.LogError("Stored file for document version {VersionId} is missing.", version.Id);
            return new AppError(ErrorKind.Unavailable, ErrorCodes.NotFound, "The file for this version is unavailable. Contact an administrator.");
        }

        // Integrity check: the bytes served must be the bytes that were uploaded and recorded.
        string actual;
        await using (verify)
        {
            actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(verify, cancellationToken));
        }

        if (!string.Equals(actual, version.Sha256, StringComparison.Ordinal))
        {
            logger.LogError("Checksum mismatch for document version {VersionId}; download refused.", version.Id);
            await audit.RecordAsync(AuditActions.DocumentDownloaded, AuditOutcome.Failure, "Document", id.ToString(),
                new Dictionary<string, string?> { ["versionId"] = version.Id.ToString(), ["reason"] = "checksum_mismatch" },
                cancellationToken: cancellationToken);
            return new AppError(ErrorKind.Unavailable, ErrorCodes.InvalidFile, "The stored file failed its integrity check and cannot be downloaded. Contact an administrator.");
        }

        Stream? content = await storage.OpenReadAsync(version.StoredFileIdentifier, cancellationToken);
        if (content is null)
        {
            return new AppError(ErrorKind.Unavailable, ErrorCodes.NotFound, "The file for this version is unavailable.");
        }

        await audit.RecordAsync(AuditActions.DocumentDownloaded, AuditOutcome.Success, "Document", id.ToString(),
            new Dictionary<string, string?>
            {
                ["versionId"] = version.Id.ToString(),
                ["versionNumber"] = version.VersionNumber.ToString(CultureInfo.InvariantCulture)
            }, cancellationToken: cancellationToken);
        return new DocumentDownload(content, version.ContentType, version.OriginalFileName, version.FileSizeBytes, version.Sha256);
    }

    public async Task<Result<DocumentPermissionsResponse>> GetPermissionsAsync(Guid id, CancellationToken cancellationToken)
    {
        Result<Document> loaded = await LoadForManagementAsync(id, cancellationToken);
        return loaded.Succeeded ? await ToPermissionsAsync(loaded.Value, cancellationToken) : loaded.Error!;
    }

    public async Task<Result<DocumentPermissionsResponse>> GrantAsync(Guid id, GrantPermissionRequest request, CancellationToken cancellationToken)
    {
        Result<Document> loaded = await LoadForManagementAsync(id, cancellationToken);
        if (!loaded.Succeeded)
        {
            return loaded.Error!;
        }

        Document document = loaded.Value;
        if (!TryParse(request.PrincipalType, out PermissionPrincipalType principalType))
        {
            return Errors.Validation("Choose User or Role.", "PrincipalType");
        }

        if (!TryParse(request.AccessLevel, out DocumentAccessLevel level) ||
            level is not (DocumentAccessLevel.View or DocumentAccessLevel.Download))
        {
            return Errors.Validation("Choose View or Download access.", "AccessLevel");
        }

        if (principalType == PermissionPrincipalType.Role)
        {
            if (document.Classification == DocumentClassification.Restricted)
            {
                return Errors.Validation("Restricted documents accept individual user grants only.", "PrincipalType");
            }

            if (!await db.Roles.AnyAsync(r => r.Id == request.PrincipalId, cancellationToken))
            {
                return Errors.Validation("Choose an existing role.", "PrincipalId");
            }
        }
        else if (!await db.Users.AnyAsync(u => u.Id == request.PrincipalId, cancellationToken))
        {
            return Errors.Validation("Choose an existing user.", "PrincipalId");
        }

        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        DocumentPermission? existing = document.Permissions.SingleOrDefault(p => principalType == PermissionPrincipalType.User
            ? p.UserId == request.PrincipalId
            : p.RoleId == request.PrincipalId);
        string? previous = existing?.AccessLevel.ToString();
        if (existing is not null)
        {
            existing.SetAccessLevel(level, clock.GetUtcNow());
        }
        else
        {
            db.DocumentPermissions.Add(principalType == PermissionPrincipalType.User
                ? DocumentPermission.ForUser(id, request.PrincipalId, level, subject.UserId, clock.GetUtcNow())
                : DocumentPermission.ForRole(id, request.PrincipalId, level, subject.UserId, clock.GetUtcNow()));
        }

        document.Touch(clock.GetUtcNow());
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (db.IsUniqueViolation(exception))
        {
            return Errors.Conflict("This permission was changed by another request. Reload and try again.");
        }

        await audit.RecordAsync(AuditActions.PermissionGranted, AuditOutcome.Success, "Document", id.ToString(),
            new Dictionary<string, string?>
            {
                ["principalType"] = principalType.ToString(),
                ["principalId"] = request.PrincipalId.ToString(),
                ["accessLevel"] = level.ToString(),
                ["previousLevel"] = previous
            }, cancellationToken: cancellationToken);
        if (previous is null)
        {
            await notifications.PublishAccessGrantedAsync(id, principalType == PermissionPrincipalType.User ? request.PrincipalId : null,
                principalType == PermissionPrincipalType.Role ? request.PrincipalId : null, subject.UserId, CancellationToken.None);
        }

        return await GetPermissionsAsync(id, cancellationToken);
    }

    public async Task<Result<DocumentPermissionsResponse>> RevokeAsync(Guid id, Guid permissionId, CancellationToken cancellationToken)
    {
        Result<Document> loaded = await LoadForManagementAsync(id, cancellationToken);
        if (!loaded.Succeeded)
        {
            return loaded.Error!;
        }

        DocumentPermission? permission = loaded.Value.Permissions.SingleOrDefault(p => p.Id == permissionId);
        if (permission is null)
        {
            return Errors.NotFound("permission");
        }

        db.DocumentPermissions.Remove(permission);
        loaded.Value.Touch(clock.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(AuditActions.PermissionRevoked, AuditOutcome.Success, "Document", id.ToString(),
            new Dictionary<string, string?>
            {
                ["principalType"] = permission.PrincipalType.ToString(),
                ["principalId"] = (permission.UserId ?? permission.RoleId)?.ToString(),
                ["accessLevel"] = permission.AccessLevel.ToString()
            }, cancellationToken: cancellationToken);
        return await GetPermissionsAsync(id, cancellationToken);
    }

    private async Task<Result<(StagedFile File, FileValidationResult Validation, MalwareScanStatus Scan, string? Engine)>> StageAsync(
        DocumentUpload upload, Guid? documentId, CancellationToken cancellationToken)
    {
        long max = options.Value.MaxUploadBytes;
        StagedFile file;
        try
        {
            file = await storage.StageAsync(upload.Content, max, cancellationToken);
        }
        catch (FileTooLargeException)
        {
            await RejectAsync(documentId, "too_large", upload.FileName, cancellationToken);
            return new AppError(ErrorKind.TooLarge, ErrorCodes.FileTooLarge,
                $"The file exceeds the {max / (1024 * 1024.0):0.#} MiB upload limit.");
        }

        FileValidationResult validation;
        await using (Stream stream = file.OpenRead())
        {
            validation = DocumentFileValidator.Validate(stream, upload.FileName, upload.ContentType);
        }

        if (!validation.IsValid)
        {
            await storage.DiscardAsync(file);
            await RejectAsync(documentId, "invalid_content", upload.FileName, cancellationToken);
            return new AppError(ErrorKind.Validation, ErrorCodes.InvalidFile, validation.Error!,
                new Dictionary<string, string[]> { ["File"] = [validation.Error!] });
        }

        if (!scanning.Value.Enabled)
        {
            return (file, validation, MalwareScanStatus.NotScanned, null);
        }

        // Phase 5: local malware scan before the file is committed to storage. Infected files are never stored.
        Security.MalwareScanResult scan;
        await using (Stream stream = file.OpenRead())
        {
            scan = await scanner.ScanAsync(stream, cancellationToken);
        }

        if (scan.Verdict == Security.MalwareScanVerdict.Infected)
        {
            await storage.DiscardAsync(file);
            await audit.RecordAsync(AuditActions.UploadMalwareDetected, AuditOutcome.Denied, "Document", documentId?.ToString(),
                new Dictionary<string, string?>
                {
                    ["engine"] = scan.Engine,
                    ["signature"] = scan.Signature,
                    ["fileName"] = FileNameSanitizer.Sanitize(upload.FileName)
                }, cancellationToken: cancellationToken);
            const string Message = "The file was rejected because the malware scanner reported a threat. It was not stored.";
            return new AppError(ErrorKind.Validation, ErrorCodes.MalwareDetected, Message,
                new Dictionary<string, string[]> { ["File"] = [Message] });
        }

        if (scan.Verdict == Security.MalwareScanVerdict.Error)
        {
            await audit.RecordAsync(AuditActions.UploadScanUnavailable, scanning.Value.FailClosed ? AuditOutcome.Failure : AuditOutcome.Success,
                "Document", documentId?.ToString(), new Dictionary<string, string?>
                {
                    ["engine"] = scan.Engine,
                    ["reason"] = scan.SafeError,
                    ["failClosed"] = scanning.Value.FailClosed.ToString()
                }, cancellationToken: cancellationToken);
            if (scanning.Value.FailClosed)
            {
                await storage.DiscardAsync(file);
                return new AppError(ErrorKind.Unavailable, ErrorCodes.ScanUnavailable,
                    "The file could not be scanned for malware, so it was not stored. Try again later or contact an administrator.");
            }

            logger.LogWarning("Malware scanning was unavailable; the upload was stored as not scanned (fail-open configuration).");
            return (file, validation, MalwareScanStatus.NotScanned, scan.Engine);
        }

        return (file, validation, MalwareScanStatus.Clean, scan.Engine);
    }

    /// <summary>
    /// Commits the file before the database row so a committed row never references a missing file;
    /// if the database write fails, the committed file is removed again.
    /// </summary>
    private async Task<Result> PersistWithFileAsync(StagedFile file, CancellationToken cancellationToken)
    {
        await storage.CommitAsync(file, cancellationToken);
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
            return Result.Success();
        }
        catch (DbUpdateException exception)
        {
            await storage.DeleteAsync(file.StoredFileIdentifier);
            if (db.IsUniqueViolation(exception))
            {
                return Errors.Conflict("Another version was uploaded at the same time. Reload and try again.");
            }

            throw;
        }
        catch
        {
            await storage.DeleteAsync(file.StoredFileIdentifier);
            throw;
        }
    }

    /// <summary>
    /// Adds the first processing job for a new version to the same unit of work as the version row, so an upload
    /// that commits always has a durable Pending job (no in-memory hand-off). Extraction happens later in the worker.
    /// </summary>
    private DocumentProcessingJob? ScheduleProcessing(Document document, DocumentVersion version, ProcessingTrigger trigger)
    {
        if (!processingOptions.Value.ScheduleOnUpload)
        {
            return null;
        }

        DocumentProcessingJob job = ProcessingJobs.Create(document.Id, version.Id, 1, trigger, processingOptions.Value,
            version.UploadedByUserId, clock.GetUtcNow());
        db.ProcessingJobs.Add(job);
        return job;
    }

    private async Task AuditScheduledAsync(Guid documentId, DocumentProcessingJob? job, CancellationToken cancellationToken)
    {
        if (job is null)
        {
            return;
        }

        processingSignal.Notify();
        await audit.RecordAsync(AuditActions.ProcessingScheduled, AuditOutcome.Success, "Document", documentId.ToString(),
            new Dictionary<string, string?>
            {
                ["versionId"] = job.DocumentVersionId.ToString(),
                ["jobId"] = job.Id.ToString(),
                ["generation"] = job.Generation.ToString(CultureInfo.InvariantCulture),
                ["trigger"] = job.Trigger.ToString()
            }, cancellationToken: cancellationToken);
    }

    private Task RejectAsync(Guid? documentId, string reason, string? fileName, CancellationToken cancellationToken) =>
        audit.RecordAsync(AuditActions.DocumentUploadRejected, AuditOutcome.Failure, "Document", documentId?.ToString(),
            new Dictionary<string, string?> { ["reason"] = reason, ["fileName"] = FileNameSanitizer.Sanitize(fileName) },
            cancellationToken: cancellationToken);

    private Task AuditVersionAsync(Document document, DocumentVersion version, CancellationToken cancellationToken) =>
        audit.RecordAsync(AuditActions.DocumentVersionUploaded, AuditOutcome.Success, "Document", document.Id.ToString(),
            new Dictionary<string, string?>
            {
                ["versionId"] = version.Id.ToString(),
                ["versionNumber"] = version.VersionNumber.ToString(CultureInfo.InvariantCulture),
                ["fileName"] = version.OriginalFileName,
                ["sizeBytes"] = version.FileSizeBytes.ToString(CultureInfo.InvariantCulture),
                ["sha256"] = version.Sha256
            }, cancellationToken: cancellationToken);

    private async Task<Result<Document>> LoadForManagementAsync(Guid id, CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        if (!subject.IsAdministrator)
        {
            return Errors.Forbidden();
        }

        Document? document = await db.Documents
            .Include(d => d.Permissions)
            .SingleOrDefaultAsync(d => d.Id == id, cancellationToken);
        return document is null ? Errors.NotFound("document") : document;
    }

    private Task<Document?> LoadAsync(Guid id, CancellationToken cancellationToken) =>
        db.Documents.AsNoTracking()
            .Include(d => d.Category)
            .Include(d => d.Versions)
            .Include(d => d.Permissions)
            .SingleOrDefaultAsync(d => d.Id == id, cancellationToken);

    private async Task<Dictionary<Guid, string>> CurrentProcessingStatusAsync(List<Guid> versionIds, CancellationToken cancellationToken) =>
        versionIds.Count == 0
            ? []
            : (await db.ProcessingJobs.AsNoTracking().Where(j => versionIds.Contains(j.DocumentVersionId))
                .Select(j => new { j.DocumentVersionId, j.Generation, j.Status }).ToListAsync(cancellationToken))
                .GroupBy(j => j.DocumentVersionId)
                .ToDictionary(g => g.Key, g => g.MaxBy(j => j.Generation)!.Status.ToString());

    private async Task<ILookup<Guid, DocumentPermission>> RelevantGrantsAsync(List<Guid> documentIds, AccessSubject subject,
        CancellationToken cancellationToken)
    {
        if (documentIds.Count == 0)
        {
            return Array.Empty<DocumentPermission>().ToLookup(p => p.DocumentId);
        }

        IReadOnlyCollection<Guid> roleIds = subject.RoleIds;
        List<DocumentPermission> grants = await db.DocumentPermissions.AsNoTracking()
            .Where(p => documentIds.Contains(p.DocumentId) &&
                (p.UserId == subject.UserId || (p.RoleId != null && roleIds.Contains(p.RoleId.Value))))
            .ToListAsync(cancellationToken);
        return grants.ToLookup(p => p.DocumentId);
    }

    private async Task<DocumentDetailsResponse> ToDetailsAsync(Document document, DocumentAccessLevel level, CancellationToken cancellationToken)
    {
        Guid currentUserId = (await subjects.ResolveAsync(cancellationToken)).UserId;
        var userIds = document.Versions.Select(v => v.UploadedByUserId).Append(document.OwnerUserId).Distinct().ToList();
        Dictionary<Guid, string> names = await NamesAsync(userIds, cancellationToken);
        List<DocumentVersionResponse> versions = document.Versions
            .OrderByDescending(v => v.VersionNumber)
            .Select(v => new DocumentVersionResponse(v.Id, v.VersionNumber, v.OriginalFileName, v.ContentType, v.FileSizeBytes,
                v.Sha256, names.GetValueOrDefault(v.UploadedByUserId, "Unknown user"), v.UploadedAtUtc, v.ChangeNote,
                v.Id == document.CurrentVersionId, v.MalwareScanStatus.ToString()))
            .ToList();
        return new DocumentDetailsResponse(document.Id, document.Title, document.Description, document.CategoryId,
            document.Category?.Name ?? string.Empty, document.Classification.ToString(), document.Status.ToString(),
            document.OwnerUserId, names.GetValueOrDefault(document.OwnerUserId, "Unknown user"),
            document.CreatedAtUtc, document.UpdatedAtUtc, document.ArchivedAtUtc, level.ToString(),
            level >= DocumentAccessLevel.Download, level == DocumentAccessLevel.Manage,
            versions.FirstOrDefault(v => v.IsCurrent), versions, document.PublicationIdentifier, document.AlternativeIdentifiers,
            await db.DocumentBookmarks.AnyAsync(b => b.DocumentId == document.Id && b.UserId == currentUserId, cancellationToken));
    }

    private async Task<DocumentPermissionsResponse> ToPermissionsAsync(Document document, CancellationToken cancellationToken)
    {
        List<DocumentPermission> grants = await db.DocumentPermissions.AsNoTracking()
            .Where(p => p.DocumentId == document.Id).OrderBy(p => p.PrincipalType).ThenBy(p => p.GrantedAtUtc)
            .ToListAsync(cancellationToken);
        var userIds = grants.Where(g => g.UserId is not null).Select(g => g.UserId!.Value)
            .Concat(grants.Select(g => g.GrantedByUserId)).Distinct().ToList();
        var users = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id))
            .Select(u => new { u.Id, u.FirstName, u.LastName, u.Email }).ToDictionaryAsync(u => u.Id, cancellationToken);
        var roles = await db.Roles.AsNoTracking().ToDictionaryAsync(r => r.Id, r => r.Name ?? string.Empty, cancellationToken);

        string Name(Guid userId) => users.TryGetValue(userId, out var u) ? $"{u.FirstName} {u.LastName}".Trim() : "Unknown user";

        return new DocumentPermissionsResponse(document.Id, document.Title, document.Classification.ToString(), document.Status.ToString(),
            DocumentAccessPolicy.DescribeDefault(document.Classification),
            DocumentAccessPolicy.RoleGrantsApply(document.Classification),
            grants.Select(g => g.PrincipalType == PermissionPrincipalType.User
                ? new DocumentPermissionResponse(g.Id, "User", g.UserId!.Value, Name(g.UserId.Value),
                    users.TryGetValue(g.UserId.Value, out var u) ? u.Email : null, g.AccessLevel.ToString(), g.GrantedAtUtc, Name(g.GrantedByUserId))
                : new DocumentPermissionResponse(g.Id, "Role", g.RoleId!.Value, roles.GetValueOrDefault(g.RoleId.Value, "Unknown role"),
                    null, g.AccessLevel.ToString(), g.GrantedAtUtc, Name(g.GrantedByUserId))).ToList());
    }

    private async Task<Dictionary<Guid, string>> NamesAsync(List<Guid> userIds, CancellationToken cancellationToken) =>
        (await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id))
            .Select(u => new { u.Id, u.FirstName, u.LastName }).ToListAsync(cancellationToken))
        .ToDictionary(u => u.Id, u => $"{u.FirstName} {u.LastName}".Trim());

    private static bool TryParse<TEnum>(string? value, out TEnum result) where TEnum : struct, Enum =>
        Enum.TryParse(value, ignoreCase: true, out result) && Enum.IsDefined(result) &&
        !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);

    private static AppError FieldError(ArgumentException exception)
    {
        string field = exception.ParamName switch
        {
            "title" => "Title",
            "description" => "Description",
            "categoryId" => "CategoryId",
            "classification" => "Classification",
            "changeNote" => "ChangeNote",
            "identifier" => "PublicationIdentifier",
            "alternatives" => "AlternativeIdentifiers",
            _ => "File"
        };
        return Errors.Validation(exception.Message.Split(" (Parameter")[0], field);
    }

    private static AppError ArchivedError() =>
        Errors.Conflict("Archived documents cannot be changed. Restore the document first.", ErrorCodes.DocumentArchived);
}

/// <summary>Role-aware dashboard statistics drawn from live data and the same access policy.</summary>
public interface IDashboardService
{
    Task<Contracts.Administration.AdminDashboardResponse> GetAdministratorAsync(CancellationToken cancellationToken);
    Task<Contracts.Administration.EmployeeDashboardResponse> GetEmployeeAsync(CancellationToken cancellationToken);
}

internal sealed class DashboardService(
    IApplicationDbContext db,
    IAccessSubjectResolver subjects,
    IDocumentService documents,
    IProcessingService processing,
    Notifications.INotificationService notifications,
    IBookmarkService bookmarks,
    IOptions<Ai.AiOptions> aiOptions,
    TimeProvider clock) : IDashboardService
{
    private static readonly string[] SecurityEvents =
    [
        AuditActions.LoginFailed, AuditActions.MfaFailed, AuditActions.DocumentAccessDenied, AuditActions.ConversationAccessDenied,
        AuditActions.UploadMalwareDetected, AuditActions.UploadScanUnavailable, AuditActions.MfaReset, AuditActions.AssistantRateLimited
    ];

    public async Task<Contracts.Administration.AdminDashboardResponse> GetAdministratorAsync(CancellationToken cancellationToken)
    {
        var userCounts = await db.Users.GroupBy(u => u.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() }).ToListAsync(cancellationToken);
        var documentCounts = await db.Documents.GroupBy(d => d.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() }).ToListAsync(cancellationToken);
        int categories = await db.DocumentCategories.CountAsync(cancellationToken);
        DateTimeOffset now = clock.GetUtcNow();
        DateTimeOffset since = now.AddHours(-24);
        int failedLogins = await db.AuditLogs.CountAsync(a => a.Action == AuditActions.LoginFailed && a.TimestampUtc >= since, cancellationToken);
        List<AuditLog> recent = await db.AuditLogs.AsNoTracking().OrderByDescending(a => a.Id).Take(8).ToListAsync(cancellationToken);

        int Users(AccountStatus status) => userCounts.FirstOrDefault(c => c.Status == status)?.Count ?? 0;
        int Docs(DocumentStatus status) => documentCounts.FirstOrDefault(c => c.Status == status)?.Count ?? 0;
        return new Contracts.Administration.AdminDashboardResponse(
            userCounts.Sum(c => c.Count), Users(AccountStatus.Active), Users(AccountStatus.PendingActivation), Users(AccountStatus.Deactivated),
            documentCounts.Sum(c => c.Count), Docs(DocumentStatus.Active), Docs(DocumentStatus.Archived), categories, failedLogins,
            recent.Select(AuditService.ToResponse).ToList(), await processing.GetSummaryAsync(cancellationToken),
            await AdministratorDetailsAsync(now, cancellationToken));
    }

    /// <summary>Phase 5 (milestone 5.9): one aggregate query per figure; lists are bounded to five rows.</summary>
    private async Task<Contracts.Administration.AdminDashboardDetailsResponse> AdministratorDetailsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        int versions = await db.DocumentVersions.CountAsync(cancellationToken);
        var classifications = await db.Documents.Where(d => d.Status == DocumentStatus.Active).GroupBy(d => d.Classification)
            .Select(g => new { g.Key, Count = g.Count() }).ToListAsync(cancellationToken);
        var uploaded = await (from v in db.DocumentVersions.AsNoTracking()
                              join d in db.Documents.AsNoTracking() on v.DocumentId equals d.Id
                              orderby v.UploadedAtUtc descending
                              select new { d.Id, d.Title, Category = d.Category!.Name, d.Classification, v.VersionNumber, v.UploadedAtUtc })
            .Take(5).ToListAsync(cancellationToken);
        var updated = await db.Documents.AsNoTracking().OrderByDescending(d => d.UpdatedAtUtc)
            .Select(d => new { d.Id, d.Title, Category = d.Category!.Name, d.Classification, Version = (int?)d.CurrentVersion!.VersionNumber, d.UpdatedAtUtc })
            .Take(5).ToListAsync(cancellationToken);

        var roles = await (from ur in db.UserRoles
                           join r in db.Roles on ur.RoleId equals r.Id
                           group ur by r.Name into g
                           select new { Role = g.Key, Count = g.Count() }).ToListAsync(cancellationToken);
        int mfaUsers = await db.Users.CountAsync(u => u.TwoFactorEnabled, cancellationToken);

        IQueryable<Domain.Processing.DocumentProcessingResult> active = db.ProcessingResults.Where(r => r.IsActive);
        int withOcr = await active.CountAsync(r => r.OcrStatus != OcrStatus.NotRequired, cancellationToken);
        int ocrIssues = await active.CountAsync(r => r.OcrStatus == OcrStatus.Partial || r.OcrStatus == OcrStatus.Failed, cancellationToken);
        var jobs = await db.EmbeddingJobs.GroupBy(j => j.Status).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(cancellationToken);
        int indexed = await db.EmbeddingJobs.Where(j => j.Status == Domain.Ai.EmbeddingJobStatus.Completed)
            .Select(j => j.DocumentVersionId).Distinct().CountAsync(cancellationToken);

        DateTimeOffset week = now.AddDays(-7);
        int answers = await db.ConversationMessages.CountAsync(m => m.Role == Domain.Ai.ConversationRole.Assistant && m.CreatedAtUtc >= week, cancellationToken);
        int datasets = await db.EvaluationDatasets.CountAsync(cancellationToken);
        var run = await (from r in db.EvaluationRuns.AsNoTracking()
                         join d in db.EvaluationDatasets.AsNoTracking() on r.DatasetId equals d.Id
                         orderby r.CreatedAtUtc descending
                         select new Contracts.Administration.DashboardEvaluationRunResponse(r.Id, d.Name, d.Version, r.Label, r.Status.ToString(),
                             r.CreatedAtUtc, r.CompletedCases, r.TotalCases)).FirstOrDefaultAsync(cancellationToken);
        var events = await db.AuditLogs.Where(a => a.TimestampUtc >= week && SecurityEvents.Contains(a.Action))
            .GroupBy(a => a.Action).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(cancellationToken);

        Ai.AiOptions ai = aiOptions.Value;
        int Jobs(Domain.Ai.EmbeddingJobStatus status) => jobs.FirstOrDefault(j => j.Key == status)?.Count ?? 0;
        int Classified(DocumentClassification c) => classifications.FirstOrDefault(x => x.Key == c)?.Count ?? 0;
        return new Contracts.Administration.AdminDashboardDetailsResponse(
            versions, Classified(DocumentClassification.Restricted), Classified(DocumentClassification.Confidential),
            uploaded.Select(u => new Contracts.Administration.DashboardDocumentResponse(u.Id, u.Title, u.Category, u.Classification.ToString(), u.VersionNumber, u.UploadedAtUtc)).ToList(),
            updated.Select(u => new Contracts.Administration.DashboardDocumentResponse(u.Id, u.Title, u.Category, u.Classification.ToString(), u.Version, u.UpdatedAtUtc)).ToList(),
            roles.FirstOrDefault(r => r.Role == SystemRoles.Administrator)?.Count ?? 0, roles.FirstOrDefault(r => r.Role == SystemRoles.Employee)?.Count ?? 0,
            mfaUsers, withOcr, ocrIssues, indexed, Jobs(Domain.Ai.EmbeddingJobStatus.Pending) + Jobs(Domain.Ai.EmbeddingJobStatus.Running),
            Jobs(Domain.Ai.EmbeddingJobStatus.Failed), ai.Enabled, ai.Enabled ? ai.Generation.Model : null, ai.Enabled ? ai.Embedding.Model : null,
            answers, datasets, run,
            SecurityEvents.Select(e => new Contracts.Administration.DashboardCountResponse(e, events.FirstOrDefault(x => x.Key == e)?.Count ?? 0)).ToList());
    }

    public async Task<Contracts.Administration.EmployeeDashboardResponse> GetEmployeeAsync(CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        // Employee figures always describe readable, active documents — even for administrators viewing them.
        IQueryable<Document> readable = DocumentAccessPolicy.FilterReadable(db.Documents.AsNoTracking(), subject)
            .Where(d => d.Status == DocumentStatus.Active);
        int accessible = await readable.CountAsync(cancellationToken);
        int categories = await readable.Select(d => d.CategoryId).Distinct().CountAsync(cancellationToken);
        PagedResponse<DocumentSummaryResponse> recent = await documents.ListAsync(
            new DocumentQuery(Status: nameof(DocumentStatus.Active), Sort: "created", Direction: "desc", PageSize: 5), cancellationToken);

        // Phase 5 (milestone 5.10): every list below is filtered by the caller's current access.
        var updated = await readable.Where(d => d.UpdatedAtUtc > d.CreatedAtUtc.AddMinutes(1)).OrderByDescending(d => d.UpdatedAtUtc)
            .Select(d => new { d.Id, d.Title, Category = d.Category!.Name, d.Classification, Version = (int?)d.CurrentVersion!.VersionNumber, d.UpdatedAtUtc })
            .Take(5).ToListAsync(cancellationToken);
        var byCategory = await readable.GroupBy(d => d.Category!.Name).Select(g => new { Name = g.Key, Count = g.Count() })
            .OrderBy(c => c.Name).Take(12).ToListAsync(cancellationToken);
        List<Contracts.Administration.DashboardConversationResponse> conversations = await db.Conversations.AsNoTracking()
            .Where(c => c.OwnerUserId == subject.UserId).OrderByDescending(c => c.LastActivityAtUtc).Take(5)
            .Select(c => new Contracts.Administration.DashboardConversationResponse(c.Id, c.Title, c.LastActivityAtUtc)).ToListAsync(cancellationToken);
        PagedResponse<Contracts.Documents.BookmarkResponse> saved = await bookmarks.ListAsync(1, 5, cancellationToken);
        int unread = await notifications.UnreadCountAsync(cancellationToken);

        var details = new Contracts.Administration.EmployeeDashboardDetailsResponse(
            updated.Select(u => new Contracts.Administration.DashboardDocumentResponse(u.Id, u.Title, u.Category, u.Classification.ToString(), u.Version, u.UpdatedAtUtc)).ToList(),
            byCategory.Select(c => new Contracts.Administration.DashboardCountResponse(c.Name, c.Count)).ToList(),
            conversations,
            saved.Items.Select(b => new Contracts.Administration.DashboardDocumentResponse(b.DocumentId, b.Title, b.CategoryName, b.Classification, null, b.BookmarkedAtUtc)).ToList(),
            saved.TotalCount, unread, aiOptions.Value.Enabled);
        return new Contracts.Administration.EmployeeDashboardResponse(accessible, categories, recent.Items, details);
    }
}
