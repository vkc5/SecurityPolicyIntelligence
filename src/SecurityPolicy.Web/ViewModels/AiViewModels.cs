using System.ComponentModel.DataAnnotations;
using SecurityPolicy.Contracts.Ai;
using SecurityPolicy.Contracts.Common;

namespace SecurityPolicy.Web.ViewModels;

public sealed class AskFormModel
{
    public Guid? ConversationId { get; set; }

    [Required(ErrorMessage = "Enter a question.")]
    [StringLength(1000, ErrorMessage = "Questions can be at most 1,000 characters.")]
    [Display(Name = "Your question")]
    public string Question { get; set; } = string.Empty;
}

public sealed record AssistantPageViewModel(
    IReadOnlyList<ConversationSummaryResponse> Conversations,
    ConversationResponse? Current,
    AiAvailabilityResponse Availability,
    AskFormModel Form)
{
    /// <summary>Example questions only (no policy content is invented): they show the kinds of questions that work well.</summary>
    public static readonly IReadOnlyList<string> Examples =
    [
        "What is the minimum password length?",
        "How do I report a security incident, and how quickly?",
        "What does NIST control AC-2 require?",
        "ما هي متطلبات كلمات المرور؟"
    ];
}

public sealed record EvidencePageViewModel(EvidencePreviewResponse Evidence, Guid? ConversationId);

public sealed record AiAdminViewModel(
    AiStatusResponse Status,
    IndexingSummaryResponse Summary,
    PagedResponse<IndexingVersionResponse> Versions,
    PagedResponse<IndexingJobResponse> Jobs,
    string? State,
    string? Search,
    string? JobStatus)
{
    public static readonly IReadOnlyList<string> States = ["NotIndexed", "Pending", "Running", "Indexed", "Outdated", "Failed", "Cancelled", "NotProcessed"];
    public static readonly IReadOnlyList<string> JobStatuses = ["Pending", "Running", "Completed", "Failed", "Cancelled"];
}

public sealed class DiagnosticsFormModel
{
    [Required(ErrorMessage = "Enter a question.")]
    [StringLength(1000)]
    public string Question { get; set; } = string.Empty;

    /// <summary>Interpret the question with the local model first, as the assistant does.</summary>
    public bool UseQueryUnderstanding { get; set; } = true;
}

public sealed record DiagnosticsViewModel(DiagnosticsFormModel Form, RetrievalDiagnosticsResponse? Result);

/// <summary>Editable, non-secret provider settings. The DeepSeek API key is never part of any form or page.</summary>
public sealed class AiProviderSettingsForm
{
    [Required] public string Mode { get; set; } = "Local";

    [Required, StringLength(80), Display(Name = "DeepSeek model")]
    public string DeepSeekModel { get; set; } = "deepseek-flash";

    [Display(Name = "Thinking mode")] public bool ThinkingEnabled { get; set; }

    [Range(256, 16384), Display(Name = "Maximum output tokens")]
    public int MaximumOutputTokens { get; set; } = 4096;

    [Range(10, 600), Display(Name = "Timeout (seconds)")]
    public int TimeoutSeconds { get; set; } = 120;

    [Display(Name = "Fall back to local AI when DeepSeek is unavailable")]
    public bool FallbackToLocal { get; set; }

    [Range(typeof(decimal), "0", "1000"), Display(Name = "Spending limit (USD)")]
    public decimal SpendingLimitUsd { get; set; } = 5m;

    [Range(typeof(decimal), "0", "100")] public decimal CacheHitPeakPerMillion { get; set; }
    [Range(typeof(decimal), "0", "100")] public decimal CacheHitOffPeakPerMillion { get; set; }
    [Range(typeof(decimal), "0", "100")] public decimal CacheMissPeakPerMillion { get; set; }
    [Range(typeof(decimal), "0", "100")] public decimal CacheMissOffPeakPerMillion { get; set; }
    [Range(typeof(decimal), "0", "100")] public decimal OutputPeakPerMillion { get; set; }
    [Range(typeof(decimal), "0", "100")] public decimal OutputOffPeakPerMillion { get; set; }

    [Display(Name = "Always budget with peak prices (recommended)")]
    public bool AlwaysUsePeakPricing { get; set; } = true;

    public int ExpectedVersion { get; set; }

    public static AiProviderSettingsForm From(AiProviderSettingsResponse s) => new()
    {
        Mode = s.Mode,
        DeepSeekModel = s.DeepSeekModel,
        ThinkingEnabled = s.ThinkingEnabled,
        MaximumOutputTokens = s.MaximumOutputTokens,
        TimeoutSeconds = s.TimeoutSeconds,
        FallbackToLocal = s.FallbackToLocal,
        SpendingLimitUsd = s.SpendingLimitUsd,
        CacheHitPeakPerMillion = s.Pricing.CacheHitPeakPerMillion,
        CacheHitOffPeakPerMillion = s.Pricing.CacheHitOffPeakPerMillion,
        CacheMissPeakPerMillion = s.Pricing.CacheMissPeakPerMillion,
        CacheMissOffPeakPerMillion = s.Pricing.CacheMissOffPeakPerMillion,
        OutputPeakPerMillion = s.Pricing.OutputPeakPerMillion,
        OutputOffPeakPerMillion = s.Pricing.OutputOffPeakPerMillion,
        AlwaysUsePeakPricing = s.Pricing.AlwaysUsePeakPricing,
        ExpectedVersion = s.Version
    };

    public UpdateAiProviderSettingsRequest ToRequest() => new(
        Mode, DeepSeekModel.Trim(), ThinkingEnabled, MaximumOutputTokens, TimeoutSeconds, FallbackToLocal, SpendingLimitUsd,
        new AiPricingDto(CacheHitPeakPerMillion, CacheHitOffPeakPerMillion, CacheMissPeakPerMillion, CacheMissOffPeakPerMillion,
            OutputPeakPerMillion, OutputOffPeakPerMillion, AlwaysUsePeakPricing),
        ExpectedVersion);
}

public sealed record AiProviderPageViewModel(AiProviderSettingsResponse Settings, AiProviderSettingsForm Form, AiConnectionTestResponse? LastTest);

public sealed record AiUsagePageViewModel(AiUsageDashboardResponse? Usage, DateOnly? From, DateOnly? To, string? Error);
