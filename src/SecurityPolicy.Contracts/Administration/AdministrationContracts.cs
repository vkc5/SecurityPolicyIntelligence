using System.ComponentModel.DataAnnotations;
using SecurityPolicy.Contracts.Documents;

namespace SecurityPolicy.Contracts.Administration;

public sealed record AuditLogResponse(
    long Id,
    DateTimeOffset TimestampUtc,
    Guid? ActorUserId,
    string? ActorEmail,
    string Action,
    string? EntityType,
    string? EntityId,
    string Outcome,
    string? IpAddress,
    IReadOnlyDictionary<string, string?> Metadata);

public sealed record AdminDashboardResponse(
    int TotalUsers,
    int ActiveUsers,
    int PendingInvitations,
    int DeactivatedUsers,
    int TotalDocuments,
    int ActiveDocuments,
    int ArchivedDocuments,
    int Categories,
    int FailedLoginsLast24Hours,
    IReadOnlyList<AuditLogResponse> RecentActivity,
    SecurityPolicy.Contracts.Processing.ProcessingSummaryResponse? Processing = null,
    AdminDashboardDetailsResponse? Details = null);

public sealed record EmployeeDashboardResponse(
    int AccessibleDocuments,
    int AvailableCategories,
    IReadOnlyList<DocumentSummaryResponse> RecentDocuments,
    EmployeeDashboardDetailsResponse? Details = null);

/// <summary>Configuration presence only. Secret values are never returned.</summary>
public sealed record EmailConfigurationStatusResponse(
    bool Enabled,
    string? Host,
    int Port,
    string Security,
    string? FromAddress,
    string? FromName,
    bool UsernameConfigured,
    bool PasswordConfigured,
    bool IsComplete,
    IReadOnlyList<string> Issues,
    IReadOnlyList<string> AllowedTestRecipients);

public sealed record EmailDiagnosticsRequest(
    bool SendTestEmail,
    [EmailAddress, StringLength(256)] string? Recipient);

public sealed record EmailDiagnosticStepResponse(string Name, string Status, string Detail, long DurationMs);

public sealed record EmailDiagnosticsResponse(
    bool Succeeded,
    IReadOnlyList<EmailDiagnosticStepResponse> Steps,
    bool? TestEmailAccepted,
    string Note);
