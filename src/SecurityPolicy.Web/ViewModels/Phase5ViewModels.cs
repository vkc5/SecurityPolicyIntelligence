using System.ComponentModel.DataAnnotations;
using SecurityPolicy.Contracts.Auth;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Contracts.Evaluation;
using SecurityPolicy.Contracts.Notifications;
using SecurityPolicy.Contracts.Search;

namespace SecurityPolicy.Web.ViewModels;

// ---- Two-factor authentication ----

public sealed class MfaPasswordViewModel
{
    [Required(ErrorMessage = "Enter your current password.")]
    [StringLength(256)]
    [DataType(DataType.Password)]
    [Display(Name = "Current password")]
    public string CurrentPassword { get; set; } = string.Empty;
}

public sealed class MfaCodeViewModel
{
    [Required(ErrorMessage = "Enter the 6-digit code from your authenticator app.")]
    [StringLength(32)]
    [Display(Name = "Code from the app")]
    public string Code { get; set; } = string.Empty;
}

public sealed class MfaVerifyViewModel
{
    [Required(ErrorMessage = "Enter your current password.")]
    [StringLength(256)]
    [DataType(DataType.Password)]
    [Display(Name = "Current password")]
    public string CurrentPassword { get; set; } = string.Empty;

    [Required(ErrorMessage = "Enter a code from your authenticator app or a recovery code.")]
    [StringLength(32)]
    [Display(Name = "Authenticator or recovery code")]
    public string Code { get; set; } = string.Empty;
}

public sealed record SecurityPageViewModel(MfaStatusResponse Status, MfaPasswordViewModel Setup, MfaVerifyViewModel Disable, MfaVerifyViewModel Regenerate);

/// <param name="QrCodeDataUri">PNG generated on this server (never by an external QR service).</param>
public sealed record MfaSetupPageViewModel(MfaSetupResponse Setup, string QrCodeDataUri, MfaCodeViewModel Confirm);

public sealed record RecoveryCodesViewModel(IReadOnlyList<string> Codes, bool FirstSetup);

public sealed class AdminMfaResetViewModel
{
    [Required(ErrorMessage = "Enter your own password to confirm.")]
    [StringLength(256)]
    [DataType(DataType.Password)]
    [Display(Name = "Your password")]
    public string AdministratorPassword { get; set; } = string.Empty;

    [StringLength(300)]
    [Display(Name = "Reason (recorded in the audit log)")]
    public string? Reason { get; set; }
}

// ---- Notifications ----

public sealed record NotificationsPageViewModel(NotificationListResponse List, bool UnreadOnly);

public sealed class NotificationPreferenceInput
{
    public string Category { get; set; } = string.Empty;
    public bool InApp { get; set; }
    public bool Email { get; set; }
}

public sealed record NotificationPreferencesPageViewModel(NotificationPreferencesResponse Preferences);

// ---- Bookmarks ----

public sealed record BookmarksPageViewModel(PagedResponse<BookmarkResponse> Bookmarks);

// ---- Version comparison ----

public sealed record ComparisonPageViewModel(
    DocumentDetailsResponse Document,
    VersionComparisonResponse? Comparison,
    string? Error,
    ChangeSummaryResponse? Summary,
    string? SummaryError);

// ---- Search ----

public sealed class SearchFilter
{
    [StringLength(300)] public string? Q { get; set; }
    public string? Mode { get; set; }
    public Guid? CategoryId { get; set; }
    public string? Format { get; set; }
    public string? Language { get; set; }
    [DataType(DataType.Date)] public DateOnly? UpdatedFrom { get; set; }
    [DataType(DataType.Date)] public DateOnly? UpdatedTo { get; set; }
    [StringLength(100)] public string? Identifier { get; set; }
    public string? Status { get; set; }
    public string? Processing { get; set; }
    public string? Sort { get; set; }
    public int Page { get; set; } = 1;

    public bool HasCriteria => !string.IsNullOrWhiteSpace(Q) || CategoryId is not null || !string.IsNullOrWhiteSpace(Format) ||
        !string.IsNullOrWhiteSpace(Language) || UpdatedFrom is not null || UpdatedTo is not null || !string.IsNullOrWhiteSpace(Identifier) ||
        !string.IsNullOrWhiteSpace(Status) || !string.IsNullOrWhiteSpace(Processing);
}

public sealed record SearchPageViewModel(SearchFilter Filter, SearchResponse? Results, IReadOnlyList<CategoryResponse> Categories, string? Error, bool IsAdministrator);

// ---- AI evaluation (administrators) ----

public sealed record EvaluationHomeViewModel(
    IReadOnlyList<EvaluationDatasetSummaryResponse> Datasets,
    PagedResponse<EvaluationRunResponse> Runs);

public sealed class CreateDatasetViewModel
{
    [Required(ErrorMessage = "Enter a dataset name.")]
    [StringLength(120)]
    public string Name { get; set; } = string.Empty;

    [Required]
    public string Purpose { get; set; } = "Regression";

    [StringLength(1000)]
    public string? Description { get; set; }

    public Guid? DerivedFromId { get; set; }

    /// <summary>JSON array of questions (see the format help on the page).</summary>
    [Required(ErrorMessage = "Paste the questions as JSON.")]
    [StringLength(2_000_000)]
    [Display(Name = "Questions (JSON)")]
    public string CasesJson { get; set; } = string.Empty;
}

public sealed record CreateDatasetPageViewModel(CreateDatasetViewModel Form, IReadOnlyList<EvaluationDatasetSummaryResponse> Datasets);

public sealed record RunPageViewModel(EvaluationRunResponse Run, PagedResponse<EvaluationResultResponse> Results, string? Verdict, string? Review);

public sealed record CompareRunsPageViewModel(PagedResponse<EvaluationRunResponse> Runs, Guid? Baseline, Guid? Candidate, EvaluationComparisonResponse? Comparison, string? Error);

public sealed record AnalyticsPageViewModel(AssistantAnalyticsResponse? Analytics, DateOnly? From, DateOnly? To, string? Error);

/// <summary>Evaluation run start page. Provider choices map to the API's per-run override; "Active" uses the current global setting.</summary>
public sealed record StartRunPageViewModel(
    EvaluationDatasetSummaryResponse Dataset,
    string Provider,
    bool? Thinking,
    string? Label,
    EvaluationCostEstimateResponse? Estimate,
    string? EstimateError)
{
    public static readonly IReadOnlyList<(string Value, string Text)> Providers =
    [
        ("Active", "Current global setting"),
        ("Ollama", "Local AI — Gemma 4 (no cost)"),
        ("DeepSeek", "Hybrid AI — DeepSeek Flash (paid)")
    ];

    public static string Normalize(string? provider) =>
        Providers.Any(p => string.Equals(p.Value, provider, StringComparison.OrdinalIgnoreCase))
            ? Providers.First(p => string.Equals(p.Value, provider, StringComparison.OrdinalIgnoreCase)).Value
            : "Active";
}
