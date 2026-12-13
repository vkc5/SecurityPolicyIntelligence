namespace SecurityPolicy.Domain.Notifications;

/// <summary>What happened. Stored as text; existing values must not be renamed.</summary>
public enum NotificationType
{
    // Employees (and administrators) — document events, delivered only to users who can read the document.
    DocumentAdded,
    DocumentUpdated,
    DocumentVersionAdded,
    DocumentAccessGranted,

    // Account security events of the recipient's own account.
    PasswordChanged,
    MfaEnabled,
    MfaDisabled,
    MfaRecoveryCodesRegenerated,
    MfaResetByAdministrator,

    // Administrators only.
    ProcessingFailed,
    OcrIssue,
    IndexingFailed
}

/// <summary>Preference groups shown to users (one switch per group and channel).</summary>
public enum NotificationCategory
{
    Documents,
    Access,
    Security,
    Operations
}

/// <summary>
/// Phase 5 in-application notification. Holds identifiers and counts only — never document titles or text: titles
/// are resolved when the notification is displayed, through the document access policy, so a notification about a
/// document the recipient can no longer read is hidden and reveals nothing. Similar unread events are aggregated
/// (<see cref="Count"/>) instead of creating one row per event (bulk uploads).
/// </summary>
public sealed class Notification
{
    public const int AggregationKeyMaxLength = 200;

    private Notification() { }

    public Notification(Guid userId, NotificationType type, Guid? documentId, string aggregationKey, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregationKey);
        if (aggregationKey.Length > AggregationKeyMaxLength)
        {
            throw new ArgumentException("The aggregation key is too long.", nameof(aggregationKey));
        }

        Id = Guid.NewGuid();
        UserId = userId;
        Type = type;
        DocumentId = documentId;
        AggregationKey = aggregationKey;
        Count = 1;
        CreatedAtUtc = now;
        UpdatedAtUtc = now;
    }

    public Guid Id { get; private set; }
    public Guid UserId { get; private set; }
    public NotificationType Type { get; private set; }

    /// <summary>The document concerned (null for account events and aggregated multi-document events).</summary>
    public Guid? DocumentId { get; private set; }

    /// <summary>Unread notifications with the same key are merged.</summary>
    public string AggregationKey { get; private set; } = string.Empty;

    public int Count { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }
    public DateTimeOffset? ReadAtUtc { get; private set; }

    public bool IsRead => ReadAtUtc is not null;

    /// <summary>Merges another occurrence; a different document turns it into an aggregate without a single target.</summary>
    public void Aggregate(Guid? documentId, DateTimeOffset now)
    {
        Count++;
        if (DocumentId != documentId)
        {
            DocumentId = null;
        }

        UpdatedAtUtc = now;
    }

    public void MarkRead(DateTimeOffset now) => ReadAtUtc ??= now;

    public void MarkUnread() => ReadAtUtc = null;

    public static NotificationCategory CategoryOf(NotificationType type) => type switch
    {
        NotificationType.DocumentAdded or NotificationType.DocumentUpdated or NotificationType.DocumentVersionAdded => NotificationCategory.Documents,
        NotificationType.DocumentAccessGranted => NotificationCategory.Access,
        NotificationType.ProcessingFailed or NotificationType.OcrIssue or NotificationType.IndexingFailed => NotificationCategory.Operations,
        _ => NotificationCategory.Security
    };
}

/// <summary>
/// Per-user switches per category and channel. A missing row means the defaults: in-app on for every category,
/// email on for Security only. Security notifications cannot be switched off in the application.
/// </summary>
public sealed class NotificationPreference
{
    private NotificationPreference() { }

    public NotificationPreference(Guid userId, NotificationCategory category, bool inApp, bool email, DateTimeOffset now)
    {
        UserId = userId;
        Category = category;
        Update(inApp, email, now);
    }

    public Guid UserId { get; private set; }
    public NotificationCategory Category { get; private set; }
    public bool InApp { get; private set; }
    public bool Email { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public void Update(bool inApp, bool email, DateTimeOffset now)
    {
        InApp = Category == NotificationCategory.Security || inApp;
        Email = email;
        UpdatedAtUtc = now;
    }

    public static (bool InApp, bool Email) Defaults(NotificationCategory category) =>
        (true, category == NotificationCategory.Security);
}
