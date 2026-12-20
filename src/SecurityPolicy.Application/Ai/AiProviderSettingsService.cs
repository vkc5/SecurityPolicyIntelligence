using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Assistant;
using SecurityPolicy.Application.Audit;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Application.Documents;
using SecurityPolicy.Contracts.Ai;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Domain.Ai;
using SecurityPolicy.Domain.Audit;

namespace SecurityPolicy.Application.Ai;

public sealed record AccountBalance(string Currency, decimal? TotalBalance, decimal? ToppedUpBalance, decimal? GrantedBalance);

/// <param name="Authenticated">The API key was accepted (proved by an authenticated request, never by the key's presence).</param>
public sealed record DeepSeekProbeResult(bool KeyConfigured, bool Reachable, bool Authenticated, bool ModelAvailable, bool? BalanceSufficient,
    IReadOnlyList<AccountBalance> Balances, string? FailureKind, string Message)
{
    public bool Succeeded => KeyConfigured && Reachable && Authenticated && ModelAvailable && BalanceSufficient != false;
}

/// <summary>Free DeepSeek checks: authentication, model availability and account balance (no tokens are generated).</summary>
public interface IDeepSeekProbe
{
    Task<DeepSeekProbeResult> CheckAsync(string model, CancellationToken cancellationToken);
}

public interface IAiProviderSettingsService
{
    Task<Result<AiProviderSettingsResponse>> GetAsync(CancellationToken cancellationToken);
    Task<Result<AiProviderSettingsResponse>> UpdateAsync(UpdateAiProviderSettingsRequest request, CancellationToken cancellationToken);
    Task<Result<AiConnectionTestResponse>> TestConnectionAsync(AiConnectionTestRequest request, CancellationToken cancellationToken);
    Task<Result<AiUsageDashboardResponse>> GetUsageAsync(DateTimeOffset? fromUtc, DateTimeOffset? toUtc, CancellationToken cancellationToken);
}

/// <summary>
/// Hybrid AI enhancement: administrator-controlled runtime AI configuration (administrators only — every method re-checks
/// the role). Switching to Hybrid is allowed only after a successful, authenticated DeepSeek check; otherwise the previous
/// configuration stays active. Changes are audited with old and new non-secret values; the API key is never read back,
/// stored or audited.
/// </summary>
internal sealed class AiProviderSettingsService(
    IApplicationDbContext db,
    IAccessSubjectResolver subjects,
    IAiRuntimeSettings runtime,
    IAiUsageLedger ledger,
    IDeepSeekProbe deepSeek,
    IAiHealthProbe localProbe,
    IGenerationRouter router,
    IEmbeddingProvider embeddings,
    IAuditService audit,
    IOptions<AiOptions> options,
    TimeProvider clock,
    ILogger<AiProviderSettingsService> logger) : IAiProviderSettingsService
{
    public const int MaximumUsageDays = 366;

    public async Task<Result<AiProviderSettingsResponse>> GetAsync(CancellationToken cancellationToken)
    {
        if (await DenyAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        return await MapAsync(await runtime.GetAsync(cancellationToken), cancellationToken);
    }

    public async Task<Result<AiProviderSettingsResponse>> UpdateAsync(UpdateAiProviderSettingsRequest request, CancellationToken cancellationToken)
    {
        if (await DenyAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        if (!Enum.TryParse(request.Mode, ignoreCase: true, out AiOperatingMode mode) || !Enum.IsDefined(mode) || int.TryParse(request.Mode, out _))
        {
            return Errors.Validation("Choose Local AI or Hybrid AI.", nameof(request.Mode));
        }

        if (request.Pricing is null)
        {
            return Errors.Validation("Enter the pricing.", nameof(request.Pricing));
        }

        var values = new AiProviderSettingsValues(mode, (request.DeepSeekModel ?? string.Empty).Trim(), request.ThinkingEnabled, request.MaximumOutputTokens,
            request.TimeoutSeconds, request.FallbackToLocal, request.SpendingLimitUsd, request.Pricing.CacheHitPeakPerMillion, request.Pricing.CacheHitOffPeakPerMillion,
            request.Pricing.CacheMissPeakPerMillion, request.Pricing.CacheMissOffPeakPerMillion, request.Pricing.OutputPeakPerMillion,
            request.Pricing.OutputOffPeakPerMillion, request.Pricing.AlwaysUsePeakPricing);
        IReadOnlyList<string> errors = values.Validate();
        if (errors.Count > 0)
        {
            return Errors.Validation(errors[0], "Settings");
        }

        RuntimeAiSettings before = await runtime.GetAsync(cancellationToken);
        if (before.Version != request.ExpectedVersion)
        {
            return Errors.Conflict("Another administrator changed the AI settings. Reload the page and apply your change again.", ErrorCodes.ConcurrencyConflict);
        }

        AiProviderSettings? row = await db.AiProviderSettings.SingleOrDefaultAsync(s => s.Id == AiProviderSettings.SingletonId, cancellationToken);
        bool activatingExternal = mode == AiOperatingMode.Hybrid &&
            (before.Mode != AiOperatingMode.Hybrid || !string.Equals(before.Values.DeepSeekModel, values.DeepSeekModel, StringComparison.Ordinal));
        if (activatingExternal)
        {
            // Never activate Hybrid AI on the strength of a configured key alone: the key, model and balance are verified.
            if (!before.ApiKeyConfigured)
            {
                return Errors.Validation("Hybrid AI cannot be activated: the DeepSeek API key is not configured on the server (User Secrets or the " +
                    "Ai__DeepSeek__ApiKey environment variable). The current configuration was kept.", nameof(request.Mode));
            }

            DeepSeekProbeResult probe = await deepSeek.CheckAsync(values.DeepSeekModel, cancellationToken);
            row = await RecordDeepSeekCheckAsync(row, probe, cancellationToken);
            if (!probe.Succeeded)
            {
                await audit.RecordAsync(AuditActions.AiProviderSettingsRejected, AuditOutcome.Failure, "AiProviderSettings", "1",
                    new Dictionary<string, string?> { ["requestedMode"] = mode.ToString(), ["reason"] = probe.FailureKind ?? "CheckFailed" }, cancellationToken: cancellationToken);
                return Errors.Validation($"Hybrid AI was not activated: {probe.Message} The current configuration was kept.", nameof(request.Mode));
            }
        }

        DateTimeOffset now = clock.GetUtcNow();
        if (row is null)
        {
            row = new AiProviderSettings(values, now);
            row.Update(values, subject.UserId, now);
            db.AiProviderSettings.Add(row);
        }
        else
        {
            row.Update(values, subject.UserId, now);
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Errors.Conflict("Another administrator changed the AI settings at the same time. Reload the page and apply your change again.", ErrorCodes.ConcurrencyConflict);
        }
        catch (DbUpdateException exception) when (db.IsUniqueViolation(exception))
        {
            return Errors.Conflict("Another administrator saved the AI settings at the same time. Reload the page and apply your change again.", ErrorCodes.ConcurrencyConflict);
        }

        Dictionary<string, string?> changes = Changes(before.Values, values);
        if (changes.Count > 0)
        {
            if (before.Mode != mode)
            {
                await audit.RecordAsync(AuditActions.AiModeChanged, AuditOutcome.Success, "AiProviderSettings", "1",
                    new Dictionary<string, string?>
                    {
                        ["oldMode"] = before.Mode.ToString(),
                        ["newMode"] = mode.ToString(),
                        ["generationProvider"] = mode == AiOperatingMode.Hybrid ? GenerationProviders.DeepSeek : before.LocalProfile.Provider
                    },
                    cancellationToken: cancellationToken);
            }

            changes["version"] = row.Version.ToString(CultureInfo.InvariantCulture);
            await audit.RecordAsync(AuditActions.AiProviderSettingsChanged, AuditOutcome.Success, "AiProviderSettings", "1", changes, cancellationToken: cancellationToken);
        }

        logger.LogInformation("AI provider settings changed to version {Version} (mode {Mode}).", row.Version, mode);
        return await MapAsync(await runtime.GetAsync(cancellationToken), cancellationToken);
    }

    public async Task<Result<AiConnectionTestResponse>> TestConnectionAsync(AiConnectionTestRequest request, CancellationToken cancellationToken)
    {
        if (await DenyAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        RuntimeAiSettings settings = await runtime.GetAsync(cancellationToken);
        DateTimeOffset now = clock.GetUtcNow();
        AiProviderSettings? row = await db.AiProviderSettings.SingleOrDefaultAsync(s => s.Id == AiProviderSettings.SingletonId, cancellationToken);
        if (string.Equals(request.Provider, GenerationProviders.Ollama, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(request.Provider, "Local", StringComparison.OrdinalIgnoreCase))
        {
            AiProviderHealth generation = await localProbe.CheckGenerationAsync(cancellationToken);
            AiProviderHealth embedding = await localProbe.CheckEmbeddingAsync(cancellationToken);
            bool ok = generation.Reachable && generation.ModelInstalled && embedding.Reachable && embedding.ModelInstalled;
            row ??= Add(settings, now);
            row.RecordOllamaCheck(ok, now);
            await db.SaveChangesAsync(cancellationToken);
            string message = ok
                ? $"Ollama is reachable; the generation model ({settings.LocalProfile.Model}) and the embedding model ({embeddings.Model.Model}) are installed."
                : !generation.Reachable ? generation.Message
                : !generation.ModelInstalled ? $"Generation model {settings.LocalProfile.Model}: {generation.Message}"
                : $"Embedding model {embeddings.Model.Model}: {embedding.Message}";
            await AuditTestAsync(GenerationProviders.Ollama, ok, ok ? null : "Unavailable", false, cancellationToken);
            return new AiConnectionTestResponse(GenerationProviders.Ollama, ok, null, generation.Reachable, null, generation.ModelInstalled && embedding.ModelInstalled,
                null, ok ? null : generation.Reachable ? "ModelMissing" : "Unavailable", message, [], now, false, null);
        }

        if (!string.Equals(request.Provider, GenerationProviders.DeepSeek, StringComparison.OrdinalIgnoreCase))
        {
            return Errors.Validation("Choose Ollama or DeepSeek.", nameof(request.Provider));
        }

        DeepSeekProbeResult probe = await deepSeek.CheckAsync(settings.Values.DeepSeekModel, cancellationToken);
        await RecordDeepSeekCheckAsync(row, probe, cancellationToken);
        bool promptSent = false;
        decimal? promptCost = null;
        string text = probe.Message;
        bool succeeded = probe.Succeeded;
        string? failure = probe.FailureKind;
        if (request.SendTestPrompt && probe.Succeeded)
        {
            // One tiny billable request through the normal session: budget-checked and recorded as ConnectionTest usage.
            GenerationProfile profile = settings.ExternalProfile with { ThinkingEnabled = false, FallbackToLocal = false };
            IGenerationSession session = await router.BeginAsync(profile, null, cancellationToken);
            var prompt = new ChatCompletionRequest("You are a connectivity test. Reply with the single word OK.", [new ChatTurn(ChatRole.User, "ping")], null, 8,
                AiOperation.ConnectionTest);
            try
            {
                ChatCompletionResult result = await session.CompleteAsync(prompt, cancellationToken);
                promptSent = true;
                promptCost = settings.Pricing.Cost(result, GenerationLimits.InputUpperBound(prompt), 8, now).Cost;
                text += string.Create(CultureInfo.InvariantCulture,
                    $" Test prompt answered ({result.PromptTokens ?? 0} input and {result.CompletionTokens ?? 0} output tokens).");
            }
            catch (AiProviderException exception)
            {
                succeeded = false;
                failure = exception.Kind.ToString();
                text += " The test prompt failed: " + exception.Message;
            }
        }

        await AuditTestAsync(GenerationProviders.DeepSeek, succeeded, failure, promptSent, cancellationToken);
        return new AiConnectionTestResponse(GenerationProviders.DeepSeek, succeeded, probe.KeyConfigured, probe.Reachable, probe.KeyConfigured ? probe.Authenticated : null,
            probe.ModelAvailable, probe.BalanceSufficient, failure, text,
            probe.Balances.Select(b => new AiAccountBalanceResponse(b.Currency, b.TotalBalance, b.ToppedUpBalance, b.GrantedBalance)).ToList(), now, promptSent, promptCost);
    }

    public async Task<Result<AiUsageDashboardResponse>> GetUsageAsync(DateTimeOffset? fromUtc, DateTimeOffset? toUtc, CancellationToken cancellationToken)
    {
        if (await DenyAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        DateTimeOffset to = (toUtc ?? clock.GetUtcNow()).ToUniversalTime();
        DateTimeOffset from = (fromUtc ?? to.AddDays(-30)).ToUniversalTime();
        if (from > to || (to - from).TotalDays > MaximumUsageDays)
        {
            return Errors.Validation($"Choose a period of at most {MaximumUsageDays} days with the start before the end.", "From");
        }

        var records = await db.AiUsageRecords.AsNoTracking().Where(r => r.CreatedAtUtc >= from && r.CreatedAtUtc <= to)
            .Select(r => new UsageRow(r.CreatedAtUtc, r.Model, r.Operation, r.Status, r.InputTokens, r.OutputTokens, r.CacheHitTokens, r.CacheMissTokens,
                r.ReasoningTokens, r.UsageReported, r.Status == AiUsageStatus.Reserved ? r.ReservedCostUsd : r.EstimatedCostUsd ?? r.ReservedCostUsd,
                r.DurationMilliseconds, r.EvaluationRunId))
            .ToListAsync(cancellationToken);
        long hit = records.Sum(r => (long)(r.CacheHitTokens ?? 0));
        long miss = records.Sum(r => (long)(r.CacheMissTokens ?? 0));
        List<int> durations = [.. records.Where(r => r.Status == AiUsageStatus.Succeeded && r.DurationMilliseconds is not null).Select(r => r.DurationMilliseconds!.Value)];

        static AiUsageGroupResponse Group(string key, IEnumerable<UsageRow> items)
        {
            List<UsageRow> list = [.. items];
            return new AiUsageGroupResponse(key, list.Count, list.Count(i => i.Status == AiUsageStatus.Failed),
                list.Sum(i => (long)(i.InputTokens ?? 0)), list.Sum(i => (long)(i.OutputTokens ?? 0)), list.Sum(i => i.Cost));
        }

        Dictionary<Guid, string> runLabels = await RunLabelsAsync(records.Where(r => r.EvaluationRunId is not null).Select(r => r.EvaluationRunId!.Value), cancellationToken);
        BudgetState budget = await ledger.GetBudgetAsync(cancellationToken);
        return new AiUsageDashboardResponse(from, to, records.Count, records.Count(r => r.Status == AiUsageStatus.Succeeded),
            records.Count(r => r.Status == AiUsageStatus.Failed), records.Count(r => r.Status == AiUsageStatus.Reserved),
            records.Sum(r => (long)(r.InputTokens ?? 0)), records.Sum(r => (long)(r.OutputTokens ?? 0)), hit, miss, records.Sum(r => (long)(r.ReasoningTokens ?? 0)),
            hit + miss == 0 ? null : Math.Round(hit / (double)(hit + miss), 4), records.Sum(r => r.Cost),
            durations.Count == 0 ? null : (int)durations.Average(), records.Count(r => r.Status == AiUsageStatus.Succeeded && !r.UsageReported),
            Budget(budget),
            [.. records.GroupBy(r => DateOnly.FromDateTime(r.CreatedAtUtc.UtcDateTime)).OrderBy(g => g.Key)
                .Select(g => new AiUsageDayResponse(g.Key, g.Count(), g.Count(r => r.Status == AiUsageStatus.Failed), g.Sum(r => (long)(r.InputTokens ?? 0)),
                    g.Sum(r => (long)(r.OutputTokens ?? 0)), g.Sum(r => r.Cost)))],
            [.. records.GroupBy(r => r.Operation).OrderByDescending(g => g.Sum(r => r.Cost)).Select(g => Group(g.Key.ToString(), g))],
            [.. records.GroupBy(r => r.Model).OrderByDescending(g => g.Sum(r => r.Cost)).Select(g => Group(g.Key, g))],
            [.. records.Where(r => r.EvaluationRunId is not null).GroupBy(r => r.EvaluationRunId!.Value).OrderByDescending(g => g.Sum(r => r.Cost))
                .Select(g => Group(runLabels.GetValueOrDefault(g.Key, g.Key.ToString()), g))]);
    }

    private sealed record UsageRow(DateTimeOffset CreatedAtUtc, string Model, AiOperation Operation, AiUsageStatus Status, int? InputTokens, int? OutputTokens,
        int? CacheHitTokens, int? CacheMissTokens, int? ReasoningTokens, bool UsageReported, decimal Cost, int? DurationMilliseconds, Guid? EvaluationRunId);

    private async Task<Dictionary<Guid, string>> RunLabelsAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken)
    {
        Guid[] distinct = [.. ids.Distinct()];
        if (distinct.Length == 0)
        {
            return [];
        }

        var runs = await (from r in db.EvaluationRuns.AsNoTracking()
                          join d in db.EvaluationDatasets.AsNoTracking() on r.DatasetId equals d.Id
                          where distinct.Contains(r.Id)
                          select new { r.Id, r.Label, d.Name, d.Version, r.CreatedAtUtc }).ToListAsync(cancellationToken);
        return runs.ToDictionary(r => r.Id, r => string.Create(CultureInfo.InvariantCulture,
            $"{r.Name} v{r.Version}{(r.Label is null ? string.Empty : " · " + r.Label)} ({r.CreatedAtUtc:yyyy-MM-dd HH:mm} UTC)"));
    }

    private static AiBudgetResponse Budget(BudgetState budget) =>
        new(budget.LimitUsd, budget.CommittedUsd, budget.InFlightUsd, budget.RemainingUsd);

    private async Task<AiProviderSettings> RecordDeepSeekCheckAsync(AiProviderSettings? row, DeepSeekProbeResult probe, CancellationToken cancellationToken)
    {
        DateTimeOffset now = clock.GetUtcNow();
        row ??= Add(await runtime.GetAsync(cancellationToken), now);
        row.RecordDeepSeekCheck(probe.Succeeded, probe.Message, now);
        await db.SaveChangesAsync(cancellationToken);
        return row;
    }

    /// <summary>Stores the current (default) values so connection-check timestamps persist; version 0 = never edited.</summary>
    private AiProviderSettings Add(RuntimeAiSettings settings, DateTimeOffset now)
    {
        var row = new AiProviderSettings(settings.Values, now);
        db.AiProviderSettings.Add(row);
        return row;
    }

    private Task AuditTestAsync(string provider, bool succeeded, string? failure, bool promptSent, CancellationToken cancellationToken) =>
        audit.RecordAsync(AuditActions.AiProviderConnectionTested, succeeded ? AuditOutcome.Success : AuditOutcome.Failure, "AiProvider", provider,
            new Dictionary<string, string?> { ["result"] = failure ?? "Succeeded", ["testPrompt"] = promptSent ? "true" : "false" }, cancellationToken: cancellationToken);

    private static Dictionary<string, string?> Changes(AiProviderSettingsValues a, AiProviderSettingsValues b)
    {
        var changes = new Dictionary<string, string?>();
        void Compare(string name, object x, object y)
        {
            string? xs = Convert.ToString(x, CultureInfo.InvariantCulture);
            string? ys = Convert.ToString(y, CultureInfo.InvariantCulture);
            if (!string.Equals(xs, ys, StringComparison.Ordinal))
            {
                changes[name] = $"{xs} -> {ys}";
            }
        }

        Compare("mode", a.Mode, b.Mode);
        Compare("deepSeekModel", a.DeepSeekModel, b.DeepSeekModel);
        Compare("thinkingEnabled", a.ThinkingEnabled, b.ThinkingEnabled);
        Compare("maximumOutputTokens", a.MaximumOutputTokens, b.MaximumOutputTokens);
        Compare("timeoutSeconds", a.TimeoutSeconds, b.TimeoutSeconds);
        Compare("fallbackToLocal", a.FallbackToLocal, b.FallbackToLocal);
        Compare("spendingLimitUsd", a.SpendingLimitUsd, b.SpendingLimitUsd);
        Compare("pricing.cacheHitPeak", a.CacheHitPeakPerMillion, b.CacheHitPeakPerMillion);
        Compare("pricing.cacheHitOffPeak", a.CacheHitOffPeakPerMillion, b.CacheHitOffPeakPerMillion);
        Compare("pricing.cacheMissPeak", a.CacheMissPeakPerMillion, b.CacheMissPeakPerMillion);
        Compare("pricing.cacheMissOffPeak", a.CacheMissOffPeakPerMillion, b.CacheMissOffPeakPerMillion);
        Compare("pricing.outputPeak", a.OutputPeakPerMillion, b.OutputPeakPerMillion);
        Compare("pricing.outputOffPeak", a.OutputOffPeakPerMillion, b.OutputOffPeakPerMillion);
        Compare("pricing.alwaysUsePeak", a.AlwaysUsePeakPricing, b.AlwaysUsePeakPricing);
        return changes;
    }

    private async Task<AiProviderSettingsResponse> MapAsync(RuntimeAiSettings s, CancellationToken cancellationToken)
    {
        string? updatedBy = null;
        if (s.UpdatedByUserId is { } id)
        {
            updatedBy = await db.Users.AsNoTracking().Where(u => u.Id == id).Select(u => (u.FirstName + " " + u.LastName).Trim()).SingleOrDefaultAsync(cancellationToken)
                ?? "Unknown user";
        }

        GenerationProfile active = s.ActiveProfile;
        AiProviderSettingsValues v = s.Values;
        EmbeddingModelInfo embedding = embeddings.Model;
        return new AiProviderSettingsResponse(options.Value.Enabled, s.Mode.ToString(), active.Provider, active.Model, active.Label, active.IsExternal,
            embedding.Provider, embedding.Model, embedding.Space, s.LocalProfile.Provider, s.LocalProfile.Model, v.DeepSeekModel, v.ThinkingEnabled,
            v.MaximumOutputTokens, v.TimeoutSeconds, v.FallbackToLocal, v.SpendingLimitUsd,
            new AiPricingDto(v.CacheHitPeakPerMillion, v.CacheHitOffPeakPerMillion, v.CacheMissPeakPerMillion, v.CacheMissOffPeakPerMillion,
                v.OutputPeakPerMillion, v.OutputOffPeakPerMillion, v.AlwaysUsePeakPricing),
            s.ApiKeyConfigured, s.Version, s.Stored, s.UpdatedAtUtc, updatedBy, s.LastOllamaSuccessAtUtc, s.LastDeepSeekSuccessAtUtc, s.LastDeepSeekCheckAtUtc,
            s.LastDeepSeekCheckMessage, Budget(await ledger.GetBudgetAsync(cancellationToken)));
    }

    private async Task<AppError?> DenyAsync(CancellationToken cancellationToken) =>
        (await subjects.ResolveAsync(cancellationToken)).IsAdministrator ? null : Errors.Forbidden();
}

/// <summary>
/// Upper-bound cost of an evaluation run with an external provider: per question, query understanding (when enabled),
/// the answer and every allowed correction attempt, each with all input tokens as cache misses, the full output limit
/// and peak prices. Real runs cost less (shorter answers, cache hits, off-peak hours). Retries after transient failures
/// are not included (failed requests are normally not billed; any that may have been are still counted by the ledger).
/// </summary>
public static class EvaluationCostEstimator
{
    public static (int CallsPerQuestion, decimal MaximumCost) Estimate(GenerationProfile profile, ProviderPricing pricing, AiOptions options, int questions)
    {
        if (!profile.IsExternal || questions <= 0)
        {
            return (0, 0m);
        }

        int understandingIn = GenerationLimits.InputUpperBound(new ChatCompletionRequest(QueryPlanner.SystemPrompt, [new ChatTurn(ChatRole.User, string.Empty)],
            QueryPlanner.ResponseSchema, 0)) + 2500;
        int answerFixed = GenerationLimits.InputUpperBound(new ChatCompletionRequest(AnswerPrompt.SystemPrompt, [new ChatTurn(ChatRole.User, string.Empty)],
            AnswerPrompt.ResponseSchema, 0));
        int answerIn = answerFixed + (int)(options.Retrieval.ContextTokenBudget * 1.5) + 800;
        int understandingOut = GenerationLimits.ExternalMaxTokens(
            new ChatCompletionRequest(string.Empty, [], null, options.Assistant.QueryUnderstandingMaximumOutputTokens), profile);
        int answerOut = GenerationLimits.ExternalMaxTokens(new ChatCompletionRequest(string.Empty, [], null, options.Generation.MaximumOutputTokens), profile);
        int corrections = options.Assistant.MaximumCorrectionAttempts;
        decimal perQuestion = (options.Assistant.QueryUnderstandingEnabled ? pricing.MaximumCost(understandingIn, understandingOut) : 0m) +
            pricing.MaximumCost(answerIn, answerOut);
        for (int i = 1; i <= corrections; i++)
        {
            perQuestion += pricing.MaximumCost(answerIn + i * (answerOut + 400), answerOut);
        }

        int calls = (options.Assistant.QueryUnderstandingEnabled ? 1 : 0) + 1 + corrections;
        return (calls, Math.Round(perQuestion * questions, 4, MidpointRounding.AwayFromZero));
    }
}
