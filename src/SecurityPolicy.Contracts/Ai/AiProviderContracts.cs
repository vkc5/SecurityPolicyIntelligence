namespace SecurityPolicy.Contracts.Ai;

// Hybrid AI enhancement — administrator provider settings, connection tests and usage. Never carries the API key.

/// <summary>Prices in USD per million tokens.</summary>
public sealed record AiPricingDto(
    decimal CacheHitPeakPerMillion,
    decimal CacheHitOffPeakPerMillion,
    decimal CacheMissPeakPerMillion,
    decimal CacheMissOffPeakPerMillion,
    decimal OutputPeakPerMillion,
    decimal OutputOffPeakPerMillion,
    bool AlwaysUsePeakPricing);

/// <summary>Application-side spending estimates. DeepSeek's own billing and balance are authoritative.</summary>
public sealed record AiBudgetResponse(decimal LimitUsd, decimal EstimatedSpentUsd, decimal InFlightUsd, decimal EstimatedRemainingUsd);

public sealed record AiProviderSettingsResponse(
    bool AiEnabled,
    string Mode,
    string ActiveProvider,
    string ActiveModel,
    string ActiveLabel,
    bool ActiveIsExternal,
    string EmbeddingProvider,
    string EmbeddingModel,
    string EmbeddingSpace,
    string LocalProvider,
    string LocalModel,
    string DeepSeekModel,
    bool ThinkingEnabled,
    int MaximumOutputTokens,
    int TimeoutSeconds,
    bool FallbackToLocal,
    decimal SpendingLimitUsd,
    AiPricingDto Pricing,
    bool ApiKeyConfigured,
    int Version,
    bool Stored,
    DateTimeOffset? UpdatedAtUtc,
    string? UpdatedBy,
    DateTimeOffset? LastOllamaSuccessAtUtc,
    DateTimeOffset? LastDeepSeekSuccessAtUtc,
    DateTimeOffset? LastDeepSeekCheckAtUtc,
    string? LastDeepSeekCheckMessage,
    AiBudgetResponse Budget);

/// <param name="Mode">Local or Hybrid.</param>
/// <param name="ExpectedVersion">The settings version the administrator edited (optimistic concurrency).</param>
public sealed record UpdateAiProviderSettingsRequest(
    string Mode,
    string DeepSeekModel,
    bool ThinkingEnabled,
    int MaximumOutputTokens,
    int TimeoutSeconds,
    bool FallbackToLocal,
    decimal SpendingLimitUsd,
    AiPricingDto Pricing,
    int ExpectedVersion);

public sealed record AiAccountBalanceResponse(string Currency, decimal? TotalBalance, decimal? ToppedUpBalance, decimal? GrantedBalance);

/// <param name="Provider">Ollama or DeepSeek.</param>
/// <param name="SendTestPrompt">DeepSeek only: also send one tiny billable prompt (tracked and budget-checked).</param>
public sealed record AiConnectionTestRequest(string Provider, bool SendTestPrompt = false);

/// <summary>Connection test outcome; null flags mean "not applicable / not checked".</summary>
public sealed record AiConnectionTestResponse(
    string Provider,
    bool Succeeded,
    bool? ApiKeyConfigured,
    bool Reachable,
    bool? Authenticated,
    bool ModelAvailable,
    bool? BalanceSufficient,
    string? FailureKind,
    string Message,
    IReadOnlyList<AiAccountBalanceResponse> Balances,
    DateTimeOffset CheckedAtUtc,
    bool TestPromptSent,
    decimal? TestPromptEstimatedCostUsd);

public sealed record AiUsageDayResponse(DateOnly Date, int Requests, int Failed, long InputTokens, long OutputTokens, decimal EstimatedCostUsd);

public sealed record AiUsageGroupResponse(string Key, int Requests, int Failed, long InputTokens, long OutputTokens, decimal EstimatedCostUsd);

/// <summary>Aggregated external usage for a period (no prompts, answers, users or conversations).</summary>
public sealed record AiUsageDashboardResponse(
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    int Requests,
    int Succeeded,
    int Failed,
    int InFlight,
    long InputTokens,
    long OutputTokens,
    long CacheHitTokens,
    long CacheMissTokens,
    long ReasoningTokens,
    double? CacheHitRate,
    decimal EstimatedCostUsd,
    int? AverageDurationMs,
    int UsageNotReported,
    AiBudgetResponse Budget,
    IReadOnlyList<AiUsageDayResponse> Daily,
    IReadOnlyList<AiUsageGroupResponse> ByOperation,
    IReadOnlyList<AiUsageGroupResponse> ByModel,
    IReadOnlyList<AiUsageGroupResponse> ByEvaluationRun);
