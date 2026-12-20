namespace SecurityPolicy.Domain.Ai;

/// <summary>How answers are generated. Embeddings, retrieval and document processing are always local.</summary>
public enum AiOperatingMode
{
    /// <summary>Generation with the local Ollama model: no automatic external AI request (only explicit administrator DeepSeek tests or evaluation runs).</summary>
    Local = 0,

    /// <summary>Generation with the external DeepSeek API; embeddings (BGE-M3), retrieval and processing stay local.</summary>
    Hybrid = 1
}

/// <summary>Which generation step a usage record belongs to (metadata only).</summary>
public enum AiOperation
{
    QueryUnderstanding = 0,
    AnswerGeneration = 1,
    AnswerCorrection = 2,
    ChangeSummary = 3,
    ConnectionTest = 4
}

public enum AiUsageStatus
{
    /// <summary>Budget reserved, request in flight (or the process stopped before it finished: counted at the reserved cost).</summary>
    Reserved = 0,
    Succeeded = 1,
    Failed = 2
}

/// <summary>
/// Hybrid AI enhancement: the persistent, administrator-controlled runtime AI settings (a single row, Id = 1). Holds
/// non-secret values only — the DeepSeek API key lives in User Secrets / environment variables and is never stored
/// here. Initial values come from configuration until an administrator saves the settings for the first time.
/// </summary>
public sealed class AiProviderSettings
{
    public const int SingletonId = 1;
    public const int ModelMaxLength = 80;
    public const int MessageMaxLength = 300;

    private AiProviderSettings() { }

    public AiProviderSettings(AiProviderSettingsValues values, DateTimeOffset now)
    {
        Id = SingletonId;
        Apply(values);
        UpdatedAtUtc = now;
    }

    public int Id { get; private set; }
    public AiOperatingMode Mode { get; private set; }
    public string DeepSeekModel { get; private set; } = string.Empty;
    public bool ThinkingEnabled { get; private set; }
    public int MaximumOutputTokens { get; private set; }
    public int TimeoutSeconds { get; private set; }
    public bool FallbackToLocal { get; private set; }
    public decimal SpendingLimitUsd { get; private set; }
    public decimal CacheHitPeakPerMillion { get; private set; }
    public decimal CacheHitOffPeakPerMillion { get; private set; }
    public decimal CacheMissPeakPerMillion { get; private set; }
    public decimal CacheMissOffPeakPerMillion { get; private set; }
    public decimal OutputPeakPerMillion { get; private set; }
    public decimal OutputOffPeakPerMillion { get; private set; }

    /// <summary>Estimates every completed request at peak rates (most conservative). False: the documented peak schedule is used.</summary>
    public bool AlwaysUsePeakPricing { get; private set; }

    /// <summary>Optimistic concurrency: incremented by every administrator change.</summary>
    public int Version { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }
    public Guid? UpdatedByUserId { get; private set; }
    public DateTimeOffset? LastOllamaSuccessAtUtc { get; private set; }
    public DateTimeOffset? LastDeepSeekSuccessAtUtc { get; private set; }
    public DateTimeOffset? LastDeepSeekCheckAtUtc { get; private set; }
    public string? LastDeepSeekCheckMessage { get; private set; }

    public AiProviderSettingsValues Values => new(Mode, DeepSeekModel, ThinkingEnabled, MaximumOutputTokens, TimeoutSeconds, FallbackToLocal,
        SpendingLimitUsd, CacheHitPeakPerMillion, CacheHitOffPeakPerMillion, CacheMissPeakPerMillion, CacheMissOffPeakPerMillion,
        OutputPeakPerMillion, OutputOffPeakPerMillion, AlwaysUsePeakPricing);

    public void Update(AiProviderSettingsValues values, Guid administratorId, DateTimeOffset now)
    {
        Apply(values);
        UpdatedByUserId = administratorId;
        UpdatedAtUtc = now;
        Version++;
    }

    public void RecordOllamaCheck(bool succeeded, DateTimeOffset now)
    {
        if (succeeded)
        {
            LastOllamaSuccessAtUtc = now;
        }
    }

    public void RecordDeepSeekCheck(bool succeeded, string message, DateTimeOffset now)
    {
        LastDeepSeekCheckAtUtc = now;
        LastDeepSeekCheckMessage = message.Length <= MessageMaxLength ? message : message[..MessageMaxLength];
        if (succeeded)
        {
            LastDeepSeekSuccessAtUtc = now;
        }
    }

    private void Apply(AiProviderSettingsValues v)
    {
        IReadOnlyList<string> errors = v.Validate();
        if (errors.Count > 0)
        {
            throw new ArgumentException(errors[0]);
        }

        Mode = v.Mode;
        DeepSeekModel = v.DeepSeekModel.Trim();
        ThinkingEnabled = v.ThinkingEnabled;
        MaximumOutputTokens = v.MaximumOutputTokens;
        TimeoutSeconds = v.TimeoutSeconds;
        FallbackToLocal = v.FallbackToLocal;
        SpendingLimitUsd = v.SpendingLimitUsd;
        CacheHitPeakPerMillion = v.CacheHitPeakPerMillion;
        CacheHitOffPeakPerMillion = v.CacheHitOffPeakPerMillion;
        CacheMissPeakPerMillion = v.CacheMissPeakPerMillion;
        CacheMissOffPeakPerMillion = v.CacheMissOffPeakPerMillion;
        OutputPeakPerMillion = v.OutputPeakPerMillion;
        OutputOffPeakPerMillion = v.OutputOffPeakPerMillion;
        AlwaysUsePeakPricing = v.AlwaysUsePeakPricing;
    }
}

/// <summary>The editable, non-secret runtime AI values (validated in one place for the domain, API and UI).</summary>
public sealed record AiProviderSettingsValues(
    AiOperatingMode Mode,
    string DeepSeekModel,
    bool ThinkingEnabled,
    int MaximumOutputTokens,
    int TimeoutSeconds,
    bool FallbackToLocal,
    decimal SpendingLimitUsd,
    decimal CacheHitPeakPerMillion,
    decimal CacheHitOffPeakPerMillion,
    decimal CacheMissPeakPerMillion,
    decimal CacheMissOffPeakPerMillion,
    decimal OutputPeakPerMillion,
    decimal OutputOffPeakPerMillion,
    bool AlwaysUsePeakPricing)
{
    public const int MinimumOutputTokens = 256;
    public const int MaximumOutputTokensLimit = 16_384;
    public const int MinimumThinkingOutputTokens = 2048;
    public const decimal MaximumSpendingLimitUsd = 1000m;
    public const decimal MaximumPricePerMillion = 100m;

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!Enum.IsDefined(Mode))
        {
            errors.Add("Choose Local AI or Hybrid AI.");
        }

        string model = DeepSeekModel?.Trim() ?? string.Empty;
        if (model.Length is 0 or > AiProviderSettings.ModelMaxLength || model.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            errors.Add($"The DeepSeek model must be a model identifier without spaces (at most {AiProviderSettings.ModelMaxLength} characters).");
        }

        if (MaximumOutputTokens is < MinimumOutputTokens or > MaximumOutputTokensLimit)
        {
            errors.Add($"Maximum output tokens must be between {MinimumOutputTokens} and {MaximumOutputTokensLimit}.");
        }
        else if (ThinkingEnabled && MaximumOutputTokens < MinimumThinkingOutputTokens)
        {
            errors.Add($"With thinking mode, maximum output tokens must be at least {MinimumThinkingOutputTokens} (reasoning shares the output limit).");
        }

        if (TimeoutSeconds is < 10 or > 600)
        {
            errors.Add("The request timeout must be between 10 and 600 seconds.");
        }

        if (SpendingLimitUsd < 0 || SpendingLimitUsd > MaximumSpendingLimitUsd)
        {
            errors.Add($"The spending limit must be between 0 and {MaximumSpendingLimitUsd} USD.");
        }

        foreach (decimal price in new[] { CacheHitPeakPerMillion, CacheHitOffPeakPerMillion, CacheMissPeakPerMillion, CacheMissOffPeakPerMillion, OutputPeakPerMillion, OutputOffPeakPerMillion })
        {
            if (price < 0 || price > MaximumPricePerMillion)
            {
                errors.Add($"Prices must be between 0 and {MaximumPricePerMillion} USD per million tokens.");
                break;
            }
        }

        if (CacheHitOffPeakPerMillion > CacheHitPeakPerMillion || CacheMissOffPeakPerMillion > CacheMissPeakPerMillion || OutputOffPeakPerMillion > OutputPeakPerMillion)
        {
            errors.Add("Off-peak prices cannot be higher than peak prices.");
        }

        return errors;
    }
}

/// <summary>
/// One billable (external) generation request attempt: tokens, estimated cost, duration and outcome. Never stores
/// prompts, answers, questions, document text or user identities — only metadata needed for cost management.
/// </summary>
public sealed class AiUsageRecord
{
    public const int ProviderMaxLength = 40;
    public const int ModelMaxLength = 80;
    public const int FailureMaxLength = 40;

    private AiUsageRecord() { }

    public AiUsageRecord(string provider, string model, AiOperation operation, bool thinking, int attempt, decimal reservedCostUsd,
        Guid? evaluationRunId, DateTimeOffset now)
    {
        Id = Guid.NewGuid();
        Provider = provider;
        Model = model.Length <= ModelMaxLength ? model : model[..ModelMaxLength];
        Operation = operation;
        Thinking = thinking;
        Attempt = attempt;
        ReservedCostUsd = reservedCostUsd;
        EvaluationRunId = evaluationRunId;
        Status = AiUsageStatus.Reserved;
        CreatedAtUtc = now;
    }

    public Guid Id { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset? CompletedAtUtc { get; private set; }
    public string Provider { get; private set; } = string.Empty;
    public string Model { get; private set; } = string.Empty;
    public AiOperation Operation { get; private set; }
    public bool Thinking { get; private set; }
    public int Attempt { get; private set; }
    public AiUsageStatus Status { get; private set; }
    public decimal ReservedCostUsd { get; private set; }
    public decimal? EstimatedCostUsd { get; private set; }
    public int? InputTokens { get; private set; }
    public int? OutputTokens { get; private set; }
    public int? CacheHitTokens { get; private set; }
    public int? CacheMissTokens { get; private set; }
    public int? ReasoningTokens { get; private set; }

    /// <summary>False when the provider did not report usage: the cost is then the conservative reserved maximum.</summary>
    public bool UsageReported { get; private set; }

    public bool PeakPricing { get; private set; }
    public int? DurationMilliseconds { get; private set; }
    public string? FailureKind { get; private set; }
    public Guid? EvaluationRunId { get; private set; }

    /// <summary>Cost actually counted against the budget: the estimate once known, otherwise the reservation.</summary>
    public decimal CountedCostUsd => Status == AiUsageStatus.Reserved ? ReservedCostUsd : EstimatedCostUsd ?? ReservedCostUsd;

    public void Succeed(int? input, int? output, int? cacheHit, int? cacheMiss, int? reasoning, bool usageReported, decimal estimatedCostUsd,
        bool peak, int durationMilliseconds, DateTimeOffset now)
    {
        Status = AiUsageStatus.Succeeded;
        InputTokens = input;
        OutputTokens = output;
        CacheHitTokens = cacheHit;
        CacheMissTokens = cacheMiss;
        ReasoningTokens = reasoning;
        UsageReported = usageReported;
        EstimatedCostUsd = estimatedCostUsd;
        PeakPricing = peak;
        DurationMilliseconds = durationMilliseconds;
        CompletedAtUtc = now;
    }

    /// <param name="mayHaveBeenBilled">The request may have reached the model (e.g. a timeout after sending): the reservation stays counted.</param>
    public void Fail(string failureKind, bool mayHaveBeenBilled, int durationMilliseconds, DateTimeOffset now)
    {
        Status = AiUsageStatus.Failed;
        FailureKind = failureKind.Length <= FailureMaxLength ? failureKind : failureKind[..FailureMaxLength];
        EstimatedCostUsd = mayHaveBeenBilled ? ReservedCostUsd : 0m;
        PeakPricing = true;
        DurationMilliseconds = durationMilliseconds;
        CompletedAtUtc = now;
    }
}
