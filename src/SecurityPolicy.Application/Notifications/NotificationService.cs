using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Audit;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Application.Documents;
using SecurityPolicy.Application.Email;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Notifications;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Documents;
using SecurityPolicy.Domain.Identity;
using SecurityPolicy.Domain.Notifications;

namespace SecurityPolicy.Application.Notifications;

/// <summary>
/// Creates notifications. Publishing never throws and never blocks the operation that triggered it: failures are logged
/// (identifiers only) and the operation's result stands. Document notifications go only to users who can read the
/// document at that moment, and every display re-checks access.
/// </summary>
public interface INotificationPublisher
{
    /// <summary>Document added, updated or new version: every active user who can read the document (except the actor).</summary>
    Task PublishDocumentAsync(Guid documentId, NotificationType type, Guid? actorUserId, CancellationToken cancellationToken);

    /// <summary>A grant to one user, or to a role (its members): only recipients who can now read the document.</summary>
    Task PublishAccessGrantedAsync(Guid documentId, Guid? userId, Guid? roleId, Guid? actorUserId, CancellationToken cancellationToken);

    /// <summary>A security event of the recipient's own account.</summary>
    Task PublishAccountAsync(Guid userId, NotificationType type, CancellationToken cancellationToken, bool sendEmail = true);

    /// <summary>Processing, OCR or indexing problems: every active administrator.</summary>
    Task PublishAdministratorsAsync(NotificationType type, Guid? documentId, CancellationToken cancellationToken);
}

public interface INotificationService
{
    Task<NotificationListResponse> ListAsync(bool unreadOnly, int? page, int? pageSize, CancellationToken cancellationToken);
    Task<int> UnreadCountAsync(CancellationToken cancellationToken);
    Task<Result<NotificationResponse>> OpenAsync(Guid id, CancellationToken cancellationToken);
    Task<Result> MarkAsync(Guid id, bool read, CancellationToken cancellationToken);
    Task<int> MarkAllReadAsync(CancellationToken cancellationToken);
    Task<NotificationPreferencesResponse> GetPreferencesAsync(CancellationToken cancellationToken);
    Task<Result<NotificationPreferencesResponse>> UpdatePreferencesAsync(UpdateNotificationPreferencesRequest request, CancellationToken cancellationToken);
}

internal sealed class NotificationPublisher(
    IApplicationDbContext db,
    IEmailQueue emailQueue,
    EmailTemplates templates,
    TimeProvider clock,
    ILogger<NotificationPublisher> logger) : INotificationPublisher
{
    private sealed record Recipient(Guid Id, string? Email, string FirstName);

    public async Task PublishDocumentAsync(Guid documentId, NotificationType type, Guid? actorUserId, CancellationToken cancellationToken)
    {
        await SafelyAsync(type, async () =>
        {
            List<Recipient> readers = await ReadersAsync(documentId, null, cancellationToken);
            string key = type == NotificationType.DocumentAdded ? "documents-added" : $"{type}:{documentId:N}";
            await DeliverAsync(readers.Where(r => r.Id != actorUserId).ToList(), type, documentId, key, cancellationToken);
        });
    }

    public async Task PublishAccessGrantedAsync(Guid documentId, Guid? userId, Guid? roleId, Guid? actorUserId, CancellationToken cancellationToken)
    {
        await SafelyAsync(NotificationType.DocumentAccessGranted, async () =>
        {
            HashSet<Guid> candidates = userId is { } single
                ? [single]
                : [.. await db.UserRoles.AsNoTracking().Where(ur => ur.RoleId == roleId).Select(ur => ur.UserId).ToListAsync(cancellationToken)];
            List<Recipient> readers = await ReadersAsync(documentId, candidates, cancellationToken);
            await DeliverAsync(readers.Where(r => r.Id != actorUserId).ToList(), NotificationType.DocumentAccessGranted, documentId,
                $"access:{documentId:N}", cancellationToken);
        });
    }

    public async Task PublishAccountAsync(Guid userId, NotificationType type, CancellationToken cancellationToken, bool sendEmail = true)
    {
        await SafelyAsync(type, async () =>
        {
            List<Recipient> recipient = await db.Users.AsNoTracking().Where(u => u.Id == userId)
                .Select(u => new Recipient(u.Id, u.Email, u.FirstName)).ToListAsync(cancellationToken);
            await DeliverAsync(recipient, type, null, type.ToString(), cancellationToken, sendEmail);
        });
    }

    public async Task PublishAdministratorsAsync(NotificationType type, Guid? documentId, CancellationToken cancellationToken)
    {
        await SafelyAsync(type, async () =>
        {
            List<Recipient> administrators = await (
                from u in db.Users.AsNoTracking()
                join ur in db.UserRoles on u.Id equals ur.UserId
                join r in db.Roles on ur.RoleId equals r.Id
                where r.Name == SystemRoles.Administrator && u.Status == AccountStatus.Active
                select new Recipient(u.Id, u.Email, u.FirstName)).Distinct().ToListAsync(cancellationToken);
            await DeliverAsync(administrators, type, documentId, "operations:" + type, cancellationToken);
        });
    }

    /// <summary>
    /// Active users who can read the document now, decided by <see cref="DocumentAccessPolicy.Evaluate"/> for each
    /// candidate (the same rules as every read path). Archived documents have no employee readers.
    /// </summary>
    private async Task<List<Recipient>> ReadersAsync(Guid documentId, HashSet<Guid>? candidates, CancellationToken cancellationToken)
    {
        Document? document = await db.Documents.AsNoTracking().Include(d => d.Permissions)
            .SingleOrDefaultAsync(d => d.Id == documentId, cancellationToken);
        if (document is null || document.Status != DocumentStatus.Active)
        {
            return [];
        }

        IQueryable<ApplicationUser> users = db.Users.AsNoTracking().Where(u => u.Status == AccountStatus.Active);
        if (candidates is not null)
        {
            Guid[] ids = [.. candidates];
            users = users.Where(u => ids.Contains(u.Id));
        }

        List<Recipient> active = await users.Select(u => new Recipient(u.Id, u.Email, u.FirstName)).ToListAsync(cancellationToken);
        Guid[] activeIds = [.. active.Select(a => a.Id)];
        var roles = (await db.UserRoles.AsNoTracking().Where(ur => activeIds.Contains(ur.UserId))
                .Select(ur => new { ur.UserId, ur.RoleId }).ToListAsync(cancellationToken))
            .ToLookup(x => x.UserId, x => x.RoleId);
        Guid? administratorRole = await db.Roles.AsNoTracking().Where(r => r.Name == SystemRoles.Administrator)
            .Select(r => (Guid?)r.Id).SingleOrDefaultAsync(cancellationToken);
        return active.Where(a =>
        {
            Guid[] roleIds = [.. roles[a.Id]];
            var subject = new AccessSubject(a.Id, administratorRole is { } admin && roleIds.Contains(admin), roleIds);
            return DocumentAccessPolicy.Evaluate(document, document.Permissions, subject) != DocumentAccessLevel.None;
        }).ToList();
    }

    private async Task DeliverAsync(List<Recipient> recipients, NotificationType type, Guid? documentId, string key,
        CancellationToken cancellationToken, bool sendEmail = true)
    {
        if (recipients.Count == 0)
        {
            return;
        }

        NotificationCategory category = Notification.CategoryOf(type);
        Guid[] ids = [.. recipients.Select(r => r.Id)];
        Dictionary<Guid, NotificationPreference> preferences = await db.NotificationPreferences.AsNoTracking()
            .Where(p => ids.Contains(p.UserId) && p.Category == category).ToDictionaryAsync(p => p.UserId, cancellationToken);
        Dictionary<Guid, Notification> unread = await db.Notifications
            .Where(n => ids.Contains(n.UserId) && n.AggregationKey == key && n.ReadAtUtc == null)
            .ToDictionaryAsync(n => n.UserId, cancellationToken);
        DateTimeOffset now = clock.GetUtcNow();
        var created = new List<Notification>();
        var emails = new List<Recipient>();
        foreach (Recipient recipient in recipients)
        {
            (bool inApp, bool email) = preferences.TryGetValue(recipient.Id, out NotificationPreference? p)
                ? (p.InApp, p.Email)
                : NotificationPreference.Defaults(category);
            if (!inApp)
            {
                continue;
            }

            if (unread.TryGetValue(recipient.Id, out Notification? existing))
            {
                // Aggregation: repeated events (bulk uploads, repeated failures) update one unread notification
                // and do not send another email.
                existing.Aggregate(documentId, now);
                continue;
            }

            var notification = new Notification(recipient.Id, type, documentId, key, now);
            db.Notifications.Add(notification);
            created.Add(notification);
            if (email && sendEmail && !string.IsNullOrWhiteSpace(recipient.Email))
            {
                emails.Add(recipient);
            }
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // A concurrent publisher created the unread notification first: nothing is lost that matters.
            Detach(created);
            return;
        }

        (string subject, string heading, string message) = EmailText(type);
        foreach (Recipient recipient in emails)
        {
            // Queued (never awaited): an email failure cannot affect the operation or the in-app notification.
            emailQueue.TryEnqueue(templates.Notice(recipient.Email!, recipient.FirstName, category.ToString().ToLowerInvariant(), subject, heading, message));
        }
    }

    private async Task SafelyAsync(NotificationType type, Func<Task> publish)
    {
        try
        {
            await publish();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Detach(db.ChangeTracker.Entries<Notification>().Where(e => e.State != EntityState.Unchanged).Select(e => e.Entity).ToList());
            logger.LogWarning("Notification of type {NotificationType} could not be created ({ExceptionType}).", type, exception.GetType().Name);
        }
    }

    private void Detach(IEnumerable<Notification> notifications)
    {
        foreach (Notification notification in notifications)
        {
            db.ChangeTracker.Entries<Notification>().Where(e => ReferenceEquals(e.Entity, notification)).ToList()
                .ForEach(e => e.State = EntityState.Detached);
        }
    }

    /// <summary>Fixed texts: no document titles, content or identifiers ever leave the application by email.</summary>
    internal static (string Subject, string Heading, string Message) EmailText(NotificationType type) => type switch
    {
        NotificationType.DocumentAdded => ("New documents are available", "New documents are available", "One or more new documents are available to you."),
        NotificationType.DocumentUpdated => ("A document was updated", "A document was updated", "The details of a document available to you were updated."),
        NotificationType.DocumentVersionAdded => ("A new document version is available", "A new version is available", "A new version of a document available to you was published."),
        NotificationType.DocumentAccessGranted => ("You were given access to a document", "New document access", "You were given access to a document."),
        NotificationType.PasswordChanged => ("Your password was changed", "Your password was changed", "The password of your account was changed. If this was not you, contact your administrator immediately."),
        NotificationType.MfaEnabled => ("Two-factor authentication was turned on", "Two-factor authentication is on", "Two-factor authentication was turned on for your account. If this was not you, contact your administrator immediately."),
        NotificationType.MfaDisabled => ("Two-factor authentication was turned off", "Two-factor authentication is off", "Two-factor authentication was turned off for your account. If this was not you, contact your administrator immediately."),
        NotificationType.MfaRecoveryCodesRegenerated => ("New recovery codes were created", "New recovery codes", "New two-factor recovery codes were created for your account; the previous codes no longer work. If this was not you, contact your administrator immediately."),
        NotificationType.MfaResetByAdministrator => ("Two-factor authentication was reset", "Two-factor authentication was reset", "An administrator removed two-factor authentication from your account and signed out your sessions. You can set it up again in My profile."),
        NotificationType.ProcessingFailed => ("Document processing failed", "Document processing failed", "Processing of a document failed. Review the processing dashboard."),
        NotificationType.OcrIssue => ("OCR needs attention", "OCR needs attention", "Text recognition (OCR) of a document did not complete. Review the processing dashboard."),
        NotificationType.IndexingFailed => ("AI indexing failed", "AI indexing failed", "Indexing of a document for the AI assistant failed. Review Administration > AI and indexing."),
        _ => ("Notification", "Notification", "There is a new notification for you.")
    };
}

internal sealed class NotificationService(
    IApplicationDbContext db,
    ICurrentUser currentUser,
    IAccessSubjectResolver subjects,
    IEmailDiagnostics email,
    IAuditService audit,
    TimeProvider clock) : INotificationService
{
    private sealed record Row(Notification Notification, string? Title);

    public async Task<NotificationListResponse> ListAsync(bool unreadOnly, int? page, int? pageSize, CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        (int p, int size) = Paging.Normalize(page, pageSize);
        IQueryable<Notification> visible = Visible(subject);
        int unread = await visible.CountAsync(n => n.ReadAtUtc == null, cancellationToken);
        IQueryable<Notification> query = unreadOnly ? visible.Where(n => n.ReadAtUtc == null) : visible;
        int total = await query.CountAsync(cancellationToken);
        List<Notification> items = await query.OrderByDescending(n => n.UpdatedAtUtc).ThenBy(n => n.Id)
            .Skip((p - 1) * size).Take(size).ToListAsync(cancellationToken);
        List<NotificationResponse> mapped = await MapAsync(items, subject, cancellationToken);
        return new NotificationListResponse(mapped, p, size, total, unread);
    }

    public async Task<int> UnreadCountAsync(CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        return await Visible(subject).CountAsync(n => n.ReadAtUtc == null, cancellationToken);
    }

    public async Task<Result<NotificationResponse>> OpenAsync(Guid id, CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        // Access is re-validated on every open: a notification about a document the caller can no longer read is not
        // found (indistinguishable from someone else's or a missing notification).
        Notification? notification = await Visible(subject).AsTracking().SingleOrDefaultAsync(n => n.Id == id, cancellationToken);
        if (notification is null)
        {
            return Errors.NotFound("notification");
        }

        notification.MarkRead(clock.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        return (await MapAsync([notification], subject, cancellationToken))[0];
    }

    public async Task<Result> MarkAsync(Guid id, bool read, CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        Notification? notification = await Visible(subject).AsTracking().SingleOrDefaultAsync(n => n.Id == id, cancellationToken);
        if (notification is null)
        {
            return Errors.NotFound("notification");
        }

        if (read)
        {
            notification.MarkRead(clock.GetUtcNow());
        }
        else if (!await db.Notifications.AnyAsync(n => n.UserId == subject.UserId && n.ReadAtUtc == null &&
                     n.AggregationKey == notification.AggregationKey && n.Id != id, cancellationToken))
        {
            notification.MarkUnread();
        }
        else
        {
            return Errors.Conflict("A newer unread notification of the same kind exists.");
        }

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }

    public async Task<int> MarkAllReadAsync(CancellationToken cancellationToken)
    {
        Guid userId = RequireUser();
        DateTimeOffset now = clock.GetUtcNow();
        return await db.Notifications.Where(n => n.UserId == userId && n.ReadAtUtc == null)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAtUtc, now), cancellationToken);
    }

    public async Task<NotificationPreferencesResponse> GetPreferencesAsync(CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        Dictionary<NotificationCategory, NotificationPreference> stored = await db.NotificationPreferences.AsNoTracking()
            .Where(p => p.UserId == subject.UserId).ToDictionaryAsync(p => p.Category, cancellationToken);
        var items = Categories(subject).Select(c =>
        {
            (bool inApp, bool mail) = stored.TryGetValue(c, out NotificationPreference? p) ? (p.InApp, p.Email) : NotificationPreference.Defaults(c);
            return new NotificationPreferenceResponse(c.ToString(), Describe(c), inApp, mail, c == NotificationCategory.Security);
        }).ToList();
        var status = email.GetStatus();
        return new NotificationPreferencesResponse(items, status.Enabled && status.IsComplete);
    }

    public async Task<Result<NotificationPreferencesResponse>> UpdatePreferencesAsync(UpdateNotificationPreferencesRequest request,
        CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        HashSet<NotificationCategory> allowed = [.. Categories(subject)];
        var parsed = new List<(NotificationCategory Category, NotificationPreferenceUpdate Update)>();
        foreach (NotificationPreferenceUpdate update in request.Preferences ?? [])
        {
            if (!Enum.TryParse(update.Category, ignoreCase: false, out NotificationCategory category) || !allowed.Contains(category))
            {
                return Errors.Validation("Choose a valid notification category.", "Preferences");
            }

            parsed.Add((category, update));
        }

        DateTimeOffset now = clock.GetUtcNow();
        Dictionary<NotificationCategory, NotificationPreference> stored = await db.NotificationPreferences
            .Where(p => p.UserId == subject.UserId).ToDictionaryAsync(p => p.Category, cancellationToken);
        foreach ((NotificationCategory category, NotificationPreferenceUpdate update) in parsed)
        {
            if (stored.TryGetValue(category, out NotificationPreference? existing))
            {
                existing.Update(update.InApp, update.Email, now);
            }
            else
            {
                db.NotificationPreferences.Add(new NotificationPreference(subject.UserId, category, update.InApp, update.Email, now));
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(AuditActions.NotificationPreferencesChanged, AuditOutcome.Success, "User", subject.UserId.ToString(),
            parsed.ToDictionary(p => p.Category.ToString(), p => (string?)$"inApp={p.Update.InApp || p.Category == NotificationCategory.Security};email={p.Update.Email}"),
            cancellationToken: cancellationToken);
        return await GetPreferencesAsync(cancellationToken);
    }

    /// <summary>
    /// The caller's notifications that may be shown: no document, or a document the caller can read now (the access
    /// policy inside the query); operational notifications only while the caller is an administrator.
    /// </summary>
    private IQueryable<Notification> Visible(AccessSubject subject)
    {
        IQueryable<Document> readable = DocumentAccessPolicy.FilterReadable(db.Documents.AsNoTracking(), subject);
        IQueryable<Notification> mine = db.Notifications.AsNoTracking().Where(n => n.UserId == subject.UserId &&
            (n.DocumentId == null || readable.Any(d => d.Id == n.DocumentId)));
        if (!subject.IsAdministrator)
        {
            mine = mine.Where(n => n.Type != NotificationType.ProcessingFailed && n.Type != NotificationType.OcrIssue &&
                n.Type != NotificationType.IndexingFailed);
        }

        return mine;
    }

    private async Task<List<NotificationResponse>> MapAsync(List<Notification> items, AccessSubject subject, CancellationToken cancellationToken)
    {
        Guid[] documentIds = [.. items.Where(n => n.DocumentId is not null).Select(n => n.DocumentId!.Value).Distinct()];
        Dictionary<Guid, string> titles = documentIds.Length == 0
            ? []
            : await DocumentAccessPolicy.FilterReadable(db.Documents.AsNoTracking(), subject).Where(d => documentIds.Contains(d.Id))
                .ToDictionaryAsync(d => d.Id, d => d.Title, cancellationToken);
        return items.Select(n =>
        {
            string? title = n.DocumentId is { } id ? titles.GetValueOrDefault(id) : null;
            (string heading, string message, string? target) = Describe(n, title);
            return new NotificationResponse(n.Id, n.Type.ToString(), Notification.CategoryOf(n.Type).ToString(), heading, message, target,
                title is null ? null : n.DocumentId, title, n.Count, n.CreatedAtUtc, n.UpdatedAtUtc, n.IsRead);
        }).ToList();
    }

    internal static (string Title, string Message, string? Target) Describe(Notification n, string? title)
    {
        string doc = title is null ? "a document" : $"“{title}”";
        bool many = n.Count > 1;
        return n.Type switch
        {
            NotificationType.DocumentAdded when title is null || many =>
                ("New documents", many ? $"{n.Count} new documents are available to you." : "A new document is available to you.", "Documents"),
            NotificationType.DocumentAdded => ("New document", $"{doc} is now available.", "Document"),
            NotificationType.DocumentUpdated => ("Document updated", $"The details of {doc} were updated" + (many ? $" ({n.Count} times)." : "."), title is null ? "Documents" : "Document"),
            NotificationType.DocumentVersionAdded => ("New version", $"A new version of {doc} was published" + (many ? $" ({n.Count} versions)." : "."), title is null ? "Documents" : "Document"),
            NotificationType.DocumentAccessGranted => ("Access granted", $"You can now open {doc}.", title is null ? "Documents" : "Document"),
            NotificationType.PasswordChanged => ("Password changed", "Your password was changed. If this was not you, contact your administrator.", "Security"),
            NotificationType.MfaEnabled => ("Two-factor authentication on", "Two-factor authentication was turned on for your account.", "Security"),
            NotificationType.MfaDisabled => ("Two-factor authentication off", "Two-factor authentication was turned off for your account.", "Security"),
            NotificationType.MfaRecoveryCodesRegenerated => ("New recovery codes", "New recovery codes were created; the previous codes no longer work.", "Security"),
            NotificationType.MfaResetByAdministrator => ("Two-factor authentication reset", "An administrator removed two-factor authentication from your account.", "Security"),
            NotificationType.ProcessingFailed => ("Processing failed", many ? $"Processing failed for {n.Count} document versions." : $"Processing of {doc} failed.", "Processing"),
            NotificationType.OcrIssue => ("OCR needs attention", many ? $"OCR did not complete for {n.Count} document versions." : $"OCR did not complete for {doc}.", "Processing"),
            NotificationType.IndexingFailed => ("AI indexing failed", many ? $"AI indexing failed {n.Count} times." : $"AI indexing of {doc} failed.", "Indexing"),
            _ => ("Notification", "There is a new notification.", null)
        };
    }

    private static IEnumerable<NotificationCategory> Categories(AccessSubject subject) =>
        Enum.GetValues<NotificationCategory>().Where(c => c != NotificationCategory.Operations || subject.IsAdministrator);

    private static string Describe(NotificationCategory category) => category switch
    {
        NotificationCategory.Documents => "New documents, updated documents and new versions you can read.",
        NotificationCategory.Access => "When you are given access to a document.",
        NotificationCategory.Security => "Changes to your password and two-factor authentication. Always shown in the application.",
        NotificationCategory.Operations => "Processing, OCR and AI indexing failures (administrators).",
        _ => string.Empty
    };

    private Guid RequireUser() => currentUser.UserId ?? throw new InvalidOperationException("An authenticated user is required.");
}
