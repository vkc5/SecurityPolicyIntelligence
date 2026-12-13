using System.ComponentModel.DataAnnotations;

namespace SecurityPolicy.Contracts.Notifications;

/// <param name="Target">Where the notification leads: Document, Documents, Security or Processing (null: nowhere).</param>
/// <param name="DocumentTitle">Resolved at display time, only for documents the caller can read now.</param>
public sealed record NotificationResponse(
    Guid Id,
    string Type,
    string Category,
    string Title,
    string Message,
    string? Target,
    Guid? DocumentId,
    string? DocumentTitle,
    int Count,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    bool IsRead);

public sealed record NotificationListResponse(
    IReadOnlyList<NotificationResponse> Items,
    int Page,
    int PageSize,
    int TotalCount,
    int UnreadCount)
{
    public int TotalPages => PageSize <= 0 ? 0 : (int)Math.Ceiling(TotalCount / (double)PageSize);
}

public sealed record UnreadCountResponse(int UnreadCount);

public sealed record MarkNotificationRequest(bool Read);

public sealed record NotificationPreferenceResponse(string Category, string Description, bool InApp, bool Email, bool InAppRequired);

public sealed record NotificationPreferencesResponse(IReadOnlyList<NotificationPreferenceResponse> Preferences, bool EmailConfigured);

public sealed record NotificationPreferenceUpdate([Required, StringLength(20)] string Category, bool InApp, bool Email);

public sealed record UpdateNotificationPreferencesRequest([Required, MaxLength(10)] IReadOnlyList<NotificationPreferenceUpdate> Preferences);
