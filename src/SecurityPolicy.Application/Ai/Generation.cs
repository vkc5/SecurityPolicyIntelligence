using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Domain.Ai;

namespace SecurityPolicy.Application.Ai;

public static class GenerationProviders
{
    public const string Ollama = AiOptions.OllamaProvider;
    public const string DeepSeek = "DeepSeek";
    public const string Test = AiOptions.TestProvider;

    public static bool IsExternal(string provider) => provider == DeepSeek;
}

/// <summary>
/// The generation settings captured once for one logical AI operation (an assistant answer, a change summary, a whole
/// evaluation run). Every generation call of the operation uses this profile, so an administrator changing the active
/// provider mid-request can never mix providers inside one answer.
/// </summary>
/// <param name="IsExternal">True when requests leave this organization's servers (DeepSeek).</param>
public sealed record GenerationProfile(
    AiOperatingMode Mode,
    string Provider,
    string Model,
    int ContextTokens,
    int MaximumOutputTokens,
    int TimeoutSeconds,
    bool ThinkingEnabled,
    double Temperature,
    bool FallbackToLocal,
    bool IsExternal,
    bool IsTestProvider)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static GenerationProfile? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<GenerationProfile>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Human-readable label, e.g. "Local AI — Gemma 4" or "Hybrid AI — DeepSeek Flash".</summary>
    public string Label => GenerationLabels.For(Provider, Model, false);
}

/// <summary>User-facing labels for the generation provider/model (never configuration details).</summary>
public static class GenerationLabels
{
    public static string For(string? provider, string? model, bool fallback)
    {
        string name = ModelName(model);
        string label = provider switch
        {
            GenerationProviders.DeepSeek => "Hybrid AI — " + name,
            GenerationProviders.Test => "Test provider — " + name,
            _ => "Local AI — " + name
        };
        return fallback ? label + " (local fallback)" : label;
    }

    public static string ModelName(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return "unknown model";
        }

        if (model.StartsWith("gemma4", StringComparison.OrdinalIgnoreCase))
        {
            return "Gemma 4";
        }

        return model.ToLowerInvariant() switch
        {
            "deepseek-flash" => "DeepSeek Flash",
            "deepseek-v4-pro" => "DeepSeek V4 Pro",
            _ => model
        };
    }
}

/// <summary>
/// Prices (USD per million tokens) for the cost estimate. Peak hours follow DeepSeek's published schedule (01:00–04:00 and
/// 06:00–10:00 UTC, Monday–Friday). Chinese public holidays are off-peak in reality, so classifying by weekday and hour
/// can only over-estimate. Budget reservations always use peak prices.
/// </summary>
public sealed record ProviderPricing(
    decimal CacheHitPeak,
    decimal CacheHitOffPeak,
    decimal CacheMissPeak,
    decimal CacheMissOffPeak,
    decimal OutputPeak,
    decimal OutputOffPeak,
    bool AlwaysPeak)
{
    private const decimal Million = 1_000_000m;

    public static bool IsPeakHour(DateTimeOffset at)
    {
        DateTimeOffset utc = at.ToUniversalTime();
        if (utc.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            return false;
        }

        int hour = utc.Hour;
        return hour is >= 1 and < 4 or >= 6 and < 10;
    }

    /// <summary>Most a request can cost: every input token a cache miss and the full output limit, at peak prices.</summary>
    public decimal MaximumCost(int inputTokensUpperBound, int maximumOutputTokens) =>
        Round((inputTokensUpperBound * CacheMissPeak + maximumOutputTokens * OutputPeak) / Million);

    /// <summary>
    /// Estimated cost of a completed request. Missing usage figures are replaced by the reserved upper bounds
    /// (conservative). Reasoning tokens are part of the output tokens (OpenAI convention); they are only added when the
    /// provider reports more reasoning tokens than output tokens, so they are never counted twice.
    /// </summary>
    public (decimal Cost, bool Peak, bool UsageComplete) Cost(ChatCompletionResult result, int inputTokensUpperBound, int maximumOutputTokens, DateTimeOffset at)
    {
        bool peak = AlwaysPeak || IsPeakHour(at);
        bool complete = result.PromptTokens is not null && result.CompletionTokens is not null;
        int prompt = result.PromptTokens ?? inputTokensUpperBound;
        int hit = Math.Clamp(result.CacheHitTokens ?? 0, 0, prompt);
        int miss = result.CacheMissTokens is { } m && result.CacheHitTokens is not null ? Math.Max(0, m) : prompt - hit;
        int output = result.CompletionTokens ?? maximumOutputTokens;
        if (result.ReasoningTokens is { } reasoning && reasoning > output)
        {
            output = reasoning;
        }

        decimal cost = (hit * (peak ? CacheHitPeak : CacheHitOffPeak) + miss * (peak ? CacheMissPeak : CacheMissOffPeak) +
            output * (peak ? OutputPeak : OutputOffPeak)) / Million;
        return (Round(cost), peak, complete);
    }

    private static decimal Round(decimal value) => Math.Round(value, 8, MidpointRounding.AwayFromZero);
}

/// <summary>The effective runtime AI settings: stored administrator settings, or configuration defaults before the first save.</summary>
public sealed record RuntimeAiSettings(
    AiProviderSettingsValues Values,
    bool Stored,
    int Version,
    DateTimeOffset? UpdatedAtUtc,
    Guid? UpdatedByUserId,
    DateTimeOffset? LastOllamaSuccessAtUtc,
    DateTimeOffset? LastDeepSeekSuccessAtUtc,
    DateTimeOffset? LastDeepSeekCheckAtUtc,
    string? LastDeepSeekCheckMessage,
    GenerationProfile LocalProfile,
    GenerationProfile ExternalProfile,
    bool ApiKeyConfigured)
{
    public AiOperatingMode Mode => Values.Mode;

    public GenerationProfile ActiveProfile => Mode == AiOperatingMode.Hybrid ? ExternalProfile : LocalProfile;

    public ProviderPricing Pricing => new(Values.CacheHitPeakPerMillion, Values.CacheHitOffPeakPerMillion, Values.CacheMissPeakPerMillion,
        Values.CacheMissOffPeakPerMillion, Values.OutputPeakPerMillion, Values.OutputOffPeakPerMillion, Values.AlwaysUsePeakPricing);
}

public interface IAiRuntimeSettings
{
    /// <summary>Reads the current settings (one small query; no cache, so every API instance sees a change at once).</summary>
    Task<RuntimeAiSettings> GetAsync(CancellationToken cancellationToken);

    /// <summary>Builds the settings for given values (used to validate a change before it is stored).</summary>
    RuntimeAiSettings Build(AiProviderSettingsValues values);
}

internal sealed class AiRuntimeSettings(IApplicationDbContext db, IOptions<AiOptions> options) : IAiRuntimeSettings
{
    public async Task<RuntimeAiSettings> GetAsync(CancellationToken cancellationToken)
    {
        AiProviderSettings? row = await db.AiProviderSettings.AsNoTracking().SingleOrDefaultAsync(s => s.Id == AiProviderSettings.SingletonId, cancellationToken);
        if (row is null)
        {
            return Build(Defaults(options.Value));
        }

        return Build(row.Values) with
        {
            Stored = true,
            Version = row.Version,
            UpdatedAtUtc = row.UpdatedAtUtc,
            UpdatedByUserId = row.UpdatedByUserId,
            LastOllamaSuccessAtUtc = row.LastOllamaSuccessAtUtc,
            LastDeepSeekSuccessAtUtc = row.LastDeepSeekSuccessAtUtc,
            LastDeepSeekCheckAtUtc = row.LastDeepSeekCheckAtUtc,
            LastDeepSeekCheckMessage = row.LastDeepSeekCheckMessage
        };
    }

    public RuntimeAiSettings Build(AiProviderSettingsValues values)
    {
        AiOptions o = options.Value;
        GenerationOptions g = o.Generation;
        bool test = g.Provider == AiOptions.TestProvider;
        var local = new GenerationProfile(AiOperatingMode.Local, g.Provider, g.Model, g.ContextTokens, g.MaximumOutputTokens, g.TimeoutSeconds,
            g.EnableThinking, g.Temperature, false, false, test);
        var external = new GenerationProfile(AiOperatingMode.Hybrid, GenerationProviders.DeepSeek, values.DeepSeekModel, o.DeepSeek.ContextTokens,
            values.MaximumOutputTokens, values.TimeoutSeconds, values.ThinkingEnabled, g.Temperature, values.FallbackToLocal, true, false);
        return new RuntimeAiSettings(values, false, 0, null, null, null, null, null, null, local, external, !string.IsNullOrWhiteSpace(o.DeepSeek.ApiKey));
    }

    public static AiProviderSettingsValues Defaults(AiOptions o)
    {
        DeepSeekOptions d = o.DeepSeek;
        AiOperatingMode mode = string.Equals(o.DefaultMode, "Hybrid", StringComparison.OrdinalIgnoreCase) ? AiOperatingMode.Hybrid : AiOperatingMode.Local;
        return new AiProviderSettingsValues(mode, d.Model, d.ThinkingEnabled, d.MaximumOutputTokens, d.TimeoutSeconds, d.FallbackToLocal, d.SpendingLimitUsd,
            d.Pricing.CacheHitPeakPerMillion, d.Pricing.CacheHitOffPeakPerMillion, d.Pricing.CacheMissPeakPerMillion, d.Pricing.CacheMissOffPeakPerMillion,
            d.Pricing.OutputPeakPerMillion, d.Pricing.OutputOffPeakPerMillion, d.Pricing.AlwaysUsePeakPricing);
    }
}

/// <summary>What a reservation covers (metadata only — never prompt text).</summary>
public sealed record UsageReservation(string Provider, string Model, AiOperation Operation, bool Thinking, int Attempt, decimal MaximumCostUsd, Guid? EvaluationRunId);

public sealed record UsageCompletion(bool Succeeded, int? InputTokens, int? OutputTokens, int? CacheHitTokens, int? CacheMissTokens, int? ReasoningTokens,
    bool UsageReported, decimal EstimatedCostUsd, bool Peak, string? FailureKind, bool MayHaveBeenBilled, int DurationMilliseconds);

/// <summary>Budget state (application-side estimates; the provider's billing and balance are authoritative).</summary>
public sealed record BudgetState(decimal LimitUsd, decimal CommittedUsd, decimal InFlightUsd)
{
    public decimal RemainingUsd => Math.Max(0, LimitUsd - CommittedUsd - InFlightUsd);
}

/// <summary>
/// Persists billable usage and enforces the application spending limit before a request is dispatched. Reservations are
/// serialized across requests and API instances (database lock), and count at their maximum cost until completed.
/// Implemented with its own database context, so it never saves a caller's unfinished changes.
/// </summary>
public interface IAiUsageLedger
{
    /// <summary>Reserves the maximum cost; throws <see cref="AiProviderException"/> (BudgetExhausted) when the limit would be exceeded.</summary>
    Task<Guid> ReserveAsync(UsageReservation reservation, CancellationToken cancellationToken);

    /// <summary>Records the outcome of a reserved request (always runs, even when the caller was cancelled).</summary>
    Task CompleteAsync(Guid reservationId, UsageCompletion completion);

    Task<BudgetState> GetBudgetAsync(CancellationToken cancellationToken);
}

/// <summary>Begins generation sessions with a captured profile.</summary>
public interface IGenerationRouter
{
    /// <param name="profile">Explicit profile (evaluation runs); null uses the active profile at this moment.</param>
    /// <param name="evaluationRunId">Associates external usage with an evaluation run.</param>
    Task<IGenerationSession> BeginAsync(GenerationProfile? profile = null, Guid? evaluationRunId = null, CancellationToken cancellationToken = default);
}

/// <summary>A logical AI operation bound to one captured profile.</summary>
public interface IGenerationSession : IChatCompletionProvider
{
    /// <summary>The profile currently used (switches to the local profile only after an allowed fallback).</summary>
    GenerationProfile Profile { get; }

    /// <summary>The profile captured when the session began.</summary>
    GenerationProfile RequestedProfile { get; }

    /// <summary>True once this session fell back from the external provider to the local one.</summary>
    bool FellBack { get; }
}

internal sealed class GenerationRouter(
    IAiRuntimeSettings settings,
    IEnumerable<IGenerationProvider> providers,
    IAiUsageLedger ledger,
    IOptions<AiOptions> options,
    TimeProvider clock,
    ILogger<GenerationRouter> logger) : IGenerationRouter
{
    public async Task<IGenerationSession> BeginAsync(GenerationProfile? profile = null, Guid? evaluationRunId = null, CancellationToken cancellationToken = default)
    {
        RuntimeAiSettings current = await settings.GetAsync(cancellationToken);
        GenerationProfile chosen = profile ?? current.ActiveProfile;
        return new GenerationSession(chosen, current.LocalProfile, current.Pricing, providers.ToList(), ledger, options.Value.DeepSeek, evaluationRunId,
            clock, logger);
    }
}

/// <summary>
/// Executes generation calls with one captured profile. Local profiles go straight to the local provider (which never
/// makes external requests and has its own bounded retries). External profiles: each attempt reserves its maximum cost
/// first (refused when the spending limit would be exceeded), is recorded with the reported usage afterwards, and is
/// retried only for transient failures (bounded; never for authentication, balance or request errors). When the
/// administrator enabled fallback, an outage switches this session — and only this session — to the local profile; the
/// actual provider is reported with every result.
/// </summary>
internal sealed class GenerationSession(
    GenerationProfile requested,
    GenerationProfile local,
    ProviderPricing pricing,
    IReadOnlyList<IGenerationProvider> providers,
    IAiUsageLedger ledger,
    DeepSeekOptions external,
    Guid? evaluationRunId,
    TimeProvider clock,
    ILogger logger) : IGenerationSession
{
    private GenerationProfile current = requested;

    public GenerationProfile Profile => current;

    public GenerationProfile RequestedProfile { get; } = requested;

    public bool FellBack { get; private set; }

    public GenerationModelInfo Model => new(current.Provider, current.Model, current.ContextTokens, current.IsTestProvider);

    public async Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken cancellationToken)
    {
        if (!current.IsExternal)
        {
            ChatCompletionResult localResult = await Provider(current.Provider).CompleteAsync(request, current, cancellationToken);
            return localResult with { Provider = current.Provider, Fallback = FellBack };
        }

        try
        {
            return await CompleteExternalAsync(request, cancellationToken);
        }
        catch (AiProviderException exception) when (current.FallbackToLocal && CanFallBack(exception.Kind) && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("External generation failed ({FailureKind}); falling back to the local provider for this operation (administrator setting).",
                exception.Kind);
            current = local;
            FellBack = true;
            ChatCompletionResult localResult = await Provider(local.Provider).CompleteAsync(request, local, cancellationToken);
            return localResult with { Provider = local.Provider, Fallback = true };
        }
    }

    private static bool CanFallBack(AiFailureKind kind) => kind is AiFailureKind.Unavailable or AiFailureKind.Timeout or AiFailureKind.RateLimited or
        AiFailureKind.Unauthorized or AiFailureKind.InsufficientBalance or AiFailureKind.BudgetExhausted or AiFailureKind.NotConfigured;

    private async Task<ChatCompletionResult> CompleteExternalAsync(ChatCompletionRequest request, CancellationToken cancellationToken)
    {
        IGenerationProvider provider = Provider(current.Provider);
        int inputUpperBound = GenerationLimits.InputUpperBound(request);
        int maxTokens = GenerationLimits.ExternalMaxTokens(request, current);
        decimal maximumCost = pricing.MaximumCost(inputUpperBound, maxTokens);
        int attempt = 0;
        bool blankRetried = false;
        while (true)
        {
            attempt++;
            cancellationToken.ThrowIfCancellationRequested();
            Guid reservation = await ledger.ReserveAsync(new UsageReservation(current.Provider, current.Model, request.Operation, current.ThinkingEnabled,
                attempt, maximumCost, evaluationRunId), cancellationToken);
            var watch = Stopwatch.StartNew();
            ChatCompletionResult? result = null;
            AiProviderException? failure = null;
            try
            {
                result = await provider.CompleteAsync(request, current, cancellationToken);
            }
            catch (AiProviderException exception)
            {
                failure = exception;
            }
            catch (OperationCanceledException)
            {
                // The caller gave up: the request may already have been processed, so its reservation stays counted.
                await ledger.CompleteAsync(reservation, new UsageCompletion(false, null, null, null, null, null, false, 0, true, "Cancelled", true,
                    (int)watch.ElapsedMilliseconds));
                throw;
            }

            if (result is not null)
            {
                (decimal cost, bool peak, bool complete) = pricing.Cost(result, inputUpperBound, maxTokens, clock.GetUtcNow());
                await ledger.CompleteAsync(reservation, new UsageCompletion(true, result.PromptTokens, result.CompletionTokens, result.CacheHitTokens,
                    result.CacheMissTokens, result.ReasoningTokens, complete, cost, peak, null, true, (int)watch.ElapsedMilliseconds));
                if (!string.IsNullOrWhiteSpace(result.Content))
                {
                    return result with { Provider = current.Provider };
                }

                if (!blankRetried && attempt <= external.MaximumRetries)
                {
                    // DeepSeek's JSON mode can return blank content; one bounded retry (billed and recorded like any attempt).
                    blankRetried = true;
                    logger.LogInformation("External generation returned blank content; retrying once.");
                    continue;
                }

                throw new AiProviderException(AiFailureKind.InvalidResponse, "The AI service returned an empty response.");
            }

            failure ??= new AiProviderException(AiFailureKind.InvalidResponse, "The AI service returned no result.");
            await ledger.CompleteAsync(reservation, new UsageCompletion(false, null, null, null, null, null, false, 0, true, failure.Kind.ToString(),
                failure.MayHaveBeenBilled, (int)watch.ElapsedMilliseconds));
            if (!failure.IsTransient || attempt > external.MaximumRetries)
            {
                logger.LogWarning("External generation failed with {FailureKind} after {Attempts} attempt(s).", failure.Kind, attempt);
                throw failure;
            }

            double backoff = external.RetryBaseDelayMilliseconds * Math.Pow(2, attempt - 1);
            TimeSpan delay = TimeSpan.FromMilliseconds(backoff + (backoff * 0.25 * Random.Shared.NextDouble()));
            logger.LogInformation("External generation attempt {Attempt} failed ({FailureKind}); retrying in {DelayMs} ms.", attempt, failure.Kind,
                (int)delay.TotalMilliseconds);
            await Task.Delay(delay, clock, cancellationToken);
        }
    }

    private IGenerationProvider Provider(string name) =>
        providers.FirstOrDefault(p => p.Name == name)
        ?? throw new AiProviderException(AiFailureKind.NotConfigured, string.Create(CultureInfo.InvariantCulture, $"The generation provider '{name}' is not available."));
}

/// <summary>Limits shared by the session (cost reservation) and the external provider (request body).</summary>
public static class GenerationLimits
{
    /// <summary>
    /// max_tokens sent to the external provider. Without thinking: the step's own limit (as in Local mode), capped by the
    /// administrator's limit. With thinking: reasoning shares max_tokens, so the administrator's limit is used.
    /// </summary>
    public static int ExternalMaxTokens(ChatCompletionRequest request, GenerationProfile profile) =>
        profile.ThinkingEnabled ? Math.Max(profile.MaximumOutputTokens, request.MaximumOutputTokens) : Math.Min(request.MaximumOutputTokens, profile.MaximumOutputTokens);

    /// <summary>
    /// Conservative prompt-token bound for the budget reservation: the larger of the planning estimate (+30 %) and half the
    /// character count, plus per-message overhead and the schema instruction added for JSON mode.
    /// </summary>
    public static int InputUpperBound(ChatCompletionRequest request)
    {
        IEnumerable<string> texts = request.Messages.Select(m => m.Content).Append(request.SystemPrompt).Append(request.JsonSchema ?? string.Empty);
        int total = 0;
        foreach (string text in texts)
        {
            total += Math.Max(TokenBudget.GenerationEstimate(text), (text.Length + 1) / 2) + 8;
        }

        return total + 64;
    }
}

/// <summary>
/// The scoped <see cref="IChatCompletionProvider"/> for callers outside the main pipelines (developer tooling such as the
/// evaluation CLI): the first call captures the active profile, and every later call in the same scope uses it.
/// </summary>
internal sealed class ActiveGenerationProvider(IGenerationRouter router, IAiRuntimeSettings settings, IOptions<AiOptions> options) : IChatCompletionProvider
{
    private IGenerationSession? session;

    public GenerationModelInfo Model
    {
        get
        {
            GenerationProfile profile = session?.Profile ?? settings.Build(AiRuntimeSettings.Defaults(options.Value)).LocalProfile;
            return new GenerationModelInfo(profile.Provider, profile.Model, profile.ContextTokens, profile.IsTestProvider);
        }
    }

    public async Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken cancellationToken)
    {
        session ??= await router.BeginAsync(null, null, cancellationToken);
        return await session.CompleteAsync(request, cancellationToken);
    }
}
