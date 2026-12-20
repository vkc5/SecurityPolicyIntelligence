using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Ai;
using SecurityPolicy.Domain.Ai;
using SecurityPolicy.Infrastructure.Ai;

namespace SecurityPolicy.UnitTests.HybridAi;

// Hybrid AI provider integration: pricing, limits, labels, settings validation, the DeepSeek request/response mapping and the
// generation session (budget, retries, fallback). All HTTP is mocked; no test can reach the real DeepSeek API.

public sealed class ProviderPricingTests
{
    private static readonly ProviderPricing Peak = new(0.006m, 0.003m, 0.30m, 0.15m, 1.20m, 0.60m, AlwaysPeak: true);
    private static readonly ProviderPricing Scheduled = Peak with { AlwaysPeak = false };

    [Theory]
    [InlineData("2026-12-21T01:00:00Z", true)]   // Monday 01:00 UTC
    [InlineData("2026-12-21T03:59:00Z", true)]
    [InlineData("2026-12-21T04:00:00Z", false)]
    [InlineData("2026-12-21T05:30:00Z", false)]
    [InlineData("2026-12-21T06:00:00Z", true)]
    [InlineData("2026-12-21T09:59:00Z", true)]
    [InlineData("2026-12-21T10:00:00Z", false)]
    [InlineData("2026-12-21T00:59:00Z", false)]
    [InlineData("2026-12-19T02:00:00Z", false)]  // Saturday
    [InlineData("2026-12-20T07:00:00Z", false)]  // Sunday
    public void PeakHoursFollowThePublishedUtcSchedule(string at, bool peak) =>
        Assert.Equal(peak, ProviderPricing.IsPeakHour(DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void MaximumCostAssumesCacheMissesFullOutputAndPeakPrices()
    {
        // 10,000 input tokens at 0.30/M + 2,000 output tokens at 1.20/M = 0.003 + 0.0024.
        Assert.Equal(0.0054m, Peak.MaximumCost(10_000, 2_000));
    }

    [Fact]
    public void CostSeparatesCacheHitsAndMisses()
    {
        var result = Result(prompt: 1_000_000, completion: 100_000, hit: 600_000, miss: 400_000);
        (decimal cost, bool peak, bool complete) = Peak.Cost(result, 2_000_000, 200_000, Monday(2));
        Assert.True(peak);
        Assert.True(complete);
        Assert.Equal(0.6m * 0.006m + 0.4m * 0.30m + 0.1m * 1.20m, cost);
    }

    [Fact]
    public void OffPeakPricesApplyOnlyOutsidePeakHoursWhenAllowed()
    {
        var result = Result(prompt: 1_000_000, completion: 0, hit: 0, miss: 1_000_000);
        Assert.Equal(0.15m, Scheduled.Cost(result, 1, 1, Monday(12)).Cost);
        Assert.Equal(0.30m, Scheduled.Cost(result, 1, 1, Monday(2)).Cost);
        Assert.Equal(0.30m, Peak.Cost(result, 1, 1, Monday(12)).Cost);
    }

    [Fact]
    public void ReasoningTokensAreNotCountedTwice()
    {
        // Reasoning tokens are part of completion tokens: 1,000 completion tokens (of which 800 reasoning) cost 1,000 output tokens.
        var included = Result(prompt: 0, completion: 1_000, hit: 0, miss: 0) with { ReasoningTokens = 800 };
        Assert.Equal(1_000m * 1.20m / 1_000_000m, Peak.Cost(included, 0, 0, Monday(2)).Cost);

        // If a provider ever reports reasoning separately (more reasoning than completion tokens), the larger figure is billed.
        var separate = Result(prompt: 0, completion: 200, hit: 0, miss: 0) with { ReasoningTokens = 900 };
        Assert.Equal(900m * 1.20m / 1_000_000m, Peak.Cost(separate, 0, 0, Monday(2)).Cost);
    }

    [Fact]
    public void MissingUsageIsEstimatedWithTheReservedUpperBounds()
    {
        var noUsage = new ChatCompletionResult("{}", null, null, "deepseek-flash", false, TimeSpan.Zero);
        (decimal cost, _, bool complete) = Peak.Cost(noUsage, 10_000, 2_000, Monday(12));
        Assert.False(complete);
        Assert.Equal(Peak.MaximumCost(10_000, 2_000), cost);
    }

    private static ChatCompletionResult Result(int prompt, int completion, int hit, int miss) =>
        new("{}", prompt, completion, "deepseek-flash", false, TimeSpan.Zero, GenerationProviders.DeepSeek, hit, miss);

    private static DateTimeOffset Monday(int hour) => new(2026, 12, 21, hour, 0, 0, TimeSpan.Zero);
}

public sealed class GenerationProfileTests
{
    [Theory]
    [InlineData("Ollama", "gemma4:e4b-it-qat", false, "Local AI — Gemma 4")]
    [InlineData("DeepSeek", "deepseek-flash", false, "Hybrid AI — DeepSeek Flash")]
    [InlineData("Ollama", "gemma4:e4b-it-qat", true, "Local AI — Gemma 4 (local fallback)")]
    [InlineData("Test", "test-model", false, "Test provider — test-model")]
    public void LabelsNameTheProviderThatActuallyGenerated(string provider, string model, bool fallback, string expected) =>
        Assert.Equal(expected, GenerationLabels.For(provider, model, fallback));

    [Fact]
    public void ProfilesRoundTripThroughJsonAndRejectGarbage()
    {
        GenerationProfile profile = Profiles.External(thinking: true);
        Assert.Equal(profile, GenerationProfile.FromJson(profile.ToJson()));
        Assert.Null(GenerationProfile.FromJson("{not json"));
        Assert.Null(GenerationProfile.FromJson(null));
        Assert.DoesNotContain("key", profile.ToJson(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExternalMaxTokensKeepsTheStepLimitWithoutThinking()
    {
        var request = Requests.Simple(maximumOutputTokens: 900);
        Assert.Equal(900, GenerationLimits.ExternalMaxTokens(request, Profiles.External(maximumOutputTokens: 4096)));
        Assert.Equal(512, GenerationLimits.ExternalMaxTokens(request, Profiles.External(maximumOutputTokens: 512)));
    }

    [Fact]
    public void ExternalMaxTokensUsesTheAdministratorLimitWithThinking()
    {
        // Reasoning shares max_tokens, so a small step limit would leave no room for the answer.
        Assert.Equal(4096, GenerationLimits.ExternalMaxTokens(Requests.Simple(maximumOutputTokens: 900), Profiles.External(thinking: true, maximumOutputTokens: 4096)));
    }

    [Fact]
    public void InputUpperBoundIsAtLeastHalfTheCharacters()
    {
        var request = new ChatCompletionRequest(new string('x', 4_000), [new ChatTurn(ChatRole.User, new string('y', 6_000))], null, 100);
        Assert.True(GenerationLimits.InputUpperBound(request) >= 5_000);
    }
}

public sealed class ProviderSettingsValidationTests
{
    [Fact]
    public void DefaultsAreValidAndLocal()
    {
        AiProviderSettingsValues values = Defaults();
        Assert.Empty(values.Validate());
        Assert.Equal(AiOperatingMode.Local, values.Mode);
        Assert.Equal(5m, values.SpendingLimitUsd);
        Assert.False(values.ThinkingEnabled);
        Assert.False(values.FallbackToLocal);
    }

    [Theory]
    [InlineData(100, false, 120, 5)]        // output tokens too low
    [InlineData(100_000, false, 120, 5)]    // output tokens too high
    [InlineData(1024, true, 120, 5)]        // thinking needs at least 2,048
    [InlineData(4096, false, 5, 5)]         // timeout too short
    [InlineData(4096, false, 120, -1)]      // negative limit
    [InlineData(4096, false, 120, 5000)]    // limit too high
    public void InvalidValuesAreRejected(int outputTokens, bool thinking, int timeout, int limit)
    {
        var values = Defaults() with { MaximumOutputTokens = outputTokens, ThinkingEnabled = thinking, TimeoutSeconds = timeout, SpendingLimitUsd = limit };
        Assert.NotEmpty(values.Validate());
    }

    [Theory]
    [InlineData("")]
    [InlineData("deepseek flash")]
    [InlineData("model\nname")]
    public void ModelIdentifiersMustBeSingleTokens(string model) =>
        Assert.NotEmpty((Defaults() with { DeepSeekModel = model }).Validate());

    [Fact]
    public void OffPeakPricesCannotExceedPeakPrices() =>
        Assert.NotEmpty((Defaults() with { OutputOffPeakPerMillion = 2m }).Validate());

    [Fact]
    public void SettingsUpdateIncrementsTheVersionAndRejectsInvalidValues()
    {
        var settings = new AiProviderSettings(Defaults(), DateTimeOffset.UnixEpoch);
        int version = settings.Version;
        settings.Update(Defaults() with { Mode = AiOperatingMode.Hybrid }, Guid.NewGuid(), DateTimeOffset.UnixEpoch.AddHours(1));
        Assert.Equal(version + 1, settings.Version);
        Assert.Equal(AiOperatingMode.Hybrid, settings.Mode);
        Assert.Throws<ArgumentException>(() => settings.Update(Defaults() with { TimeoutSeconds = 1 }, Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        Assert.Equal(AiOperatingMode.Hybrid, settings.Mode);
    }

    [Fact]
    public void FailedUsageCostsNothingUnlessItMayHaveBeenBilled()
    {
        var notSent = new AiUsageRecord("DeepSeek", "deepseek-flash", AiOperation.AnswerGeneration, false, 1, 0.01m, null, DateTimeOffset.UnixEpoch);
        Assert.Equal(0.01m, notSent.CountedCostUsd); // reserved: counts at the maximum
        notSent.Fail("Unavailable", mayHaveBeenBilled: false, 10, DateTimeOffset.UnixEpoch);
        Assert.Equal(0m, notSent.CountedCostUsd);

        var timedOut = new AiUsageRecord("DeepSeek", "deepseek-flash", AiOperation.AnswerGeneration, false, 1, 0.01m, null, DateTimeOffset.UnixEpoch);
        timedOut.Fail("Timeout", mayHaveBeenBilled: true, 10, DateTimeOffset.UnixEpoch);
        Assert.Equal(0.01m, timedOut.CountedCostUsd);
    }

    [Fact]
    public void ApiKeyFormatIsValidatedWithoutEchoingTheKey()
    {
        var options = new AiOptions { DeepSeek = { ApiKey = "sk-secret value" } };
        ValidateOptionsResult result = new AiOptionsValidator().Validate(null, options);
        Assert.True(result.Failed);
        Assert.DoesNotContain("sk-secret", result.FailureMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://api.deepseek.com")]
    [InlineData("ftp://api.deepseek.com")]
    public void DeepSeekBaseUrlMustUseHttps(string url)
    {
        var options = new AiOptions { DeepSeek = { BaseUrl = url } };
        Assert.True(new AiOptionsValidator().Validate(null, options).Failed);
    }

    [Fact]
    public void ServerDefaultsPassValidation() => Assert.True(new AiOptionsValidator().Validate(null, new AiOptions()).Succeeded);

    internal static AiProviderSettingsValues Defaults() => AiRuntimeSettings.Defaults(new AiOptions());
}

public sealed class DeepSeekRequestTests
{
    [Fact]
    public void ThinkingIsDisabledExplicitlyAndTemperatureIsSent()
    {
        Dictionary<string, object?> body = DeepSeekChatProvider.BuildRequest(Requests.Simple(), Profiles.External());
        JsonElement json = Serialize(body);
        Assert.Equal("disabled", json.GetProperty("thinking").GetProperty("type").GetString());
        Assert.Equal("deepseek-flash", json.GetProperty("model").GetString());
        Assert.False(json.GetProperty("stream").GetBoolean());
        Assert.True(json.TryGetProperty("temperature", out _));
        Assert.False(json.TryGetProperty("response_format", out _));
    }

    [Fact]
    public void ThinkingModeOmitsTemperature()
    {
        JsonElement json = Serialize(DeepSeekChatProvider.BuildRequest(Requests.Simple(), Profiles.External(thinking: true)));
        Assert.Equal("enabled", json.GetProperty("thinking").GetProperty("type").GetString());
        Assert.False(json.TryGetProperty("temperature", out _));
    }

    [Fact]
    public void StructuredStepsUseJsonObjectModeWithTheSchemaInTheSystemPrompt()
    {
        var request = new ChatCompletionRequest("Answer from the evidence.", [new ChatTurn(ChatRole.User, "Question")], "{\"type\":\"object\"}", 500);
        JsonElement json = Serialize(DeepSeekChatProvider.BuildRequest(request, Profiles.External()));
        Assert.Equal("json_object", json.GetProperty("response_format").GetProperty("type").GetString());
        string system = json.GetProperty("messages")[0].GetProperty("content").GetString()!;
        Assert.Contains("json", system, StringComparison.Ordinal); // DeepSeek requires the word "json" in the prompt
        Assert.Contains("{\"type\":\"object\"}", system, StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyTheRequestMessagesAreSent()
    {
        var request = new ChatCompletionRequest("System", [new ChatTurn(ChatRole.User, "Q1"), new ChatTurn(ChatRole.Assistant, "A1"), new ChatTurn(ChatRole.User, "Q2")], null, 100);
        JsonElement messages = Serialize(DeepSeekChatProvider.BuildRequest(request, Profiles.External())).GetProperty("messages");
        Assert.Equal(["system", "user", "assistant", "user"], messages.EnumerateArray().Select(m => m.GetProperty("role").GetString()));
        Assert.Equal(["System", "Q1", "A1", "Q2"], messages.EnumerateArray().Select(m => m.GetProperty("content").GetString()));
    }

    private static JsonElement Serialize(object body) => JsonSerializer.SerializeToElement(body, DeepSeekClient.Json);
}

public sealed class DeepSeekTransportTests
{
    private const string Key = "sk-unit-test-0000";

    [Fact]
    public async Task ParsesUsageAndNeverReturnsReasoningText()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """
            {"model":"deepseek-flash","choices":[{"message":{"content":"{\"a\":1}","reasoning_content":"SECRET CHAIN OF THOUGHT"},"finish_reason":"stop"}],
             "usage":{"prompt_tokens":120,"completion_tokens":40,"prompt_cache_hit_tokens":100,"prompt_cache_miss_tokens":20,"completion_tokens_details":{"reasoning_tokens":25}}}
            """));
        ChatCompletionResult result = await Provider(handler).CompleteAsync(Requests.Simple(), Profiles.External(), CancellationToken.None);
        Assert.Equal("{\"a\":1}", result.Content);
        Assert.DoesNotContain("SECRET", result.Content, StringComparison.Ordinal);
        Assert.Equal((120, 40, 100, 20, 25), (result.PromptTokens!.Value, result.CompletionTokens!.Value, result.CacheHitTokens!.Value, result.CacheMissTokens!.Value, result.ReasoningTokens!.Value));
        Assert.Equal(GenerationProviders.DeepSeek, result.Provider);

        HttpRequestMessage sent = Assert.Single(handler.Requests);
        Assert.Equal("Bearer", sent.Headers.Authorization!.Scheme);
        Assert.Equal(Key, sent.Headers.Authorization.Parameter);
        Assert.Equal("https://api.deepseek.test/chat/completions", sent.RequestUri!.ToString());
    }

    [Fact]
    public async Task KeepAliveBlankLinesBeforeTheJsonAreAccepted()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, "\n\n\n{\"choices\":[{\"message\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}"));
        ChatCompletionResult result = await Provider(handler).CompleteAsync(Requests.Simple(), Profiles.External(), CancellationToken.None);
        Assert.Equal("ok", result.Content);
        Assert.Null(result.PromptTokens);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "{}", AiFailureKind.Unauthorized, false)]
    [InlineData(HttpStatusCode.PaymentRequired, "{}", AiFailureKind.InsufficientBalance, false)]
    [InlineData(HttpStatusCode.TooManyRequests, "{}", AiFailureKind.RateLimited, false)]
    [InlineData(HttpStatusCode.BadRequest, "{\"error\":{\"message\":\"This model's maximum context length is exceeded\"}}", AiFailureKind.InputTooLong, false)]
    [InlineData(HttpStatusCode.UnprocessableEntity, "{}", AiFailureKind.Rejected, false)]
    [InlineData(HttpStatusCode.InternalServerError, "{}", AiFailureKind.Unavailable, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{}", AiFailureKind.Unavailable, false)]
    [InlineData(HttpStatusCode.GatewayTimeout, "{}", AiFailureKind.Timeout, true)]
    public async Task HttpErrorsMapToSafeFailureKinds(HttpStatusCode status, string body, AiFailureKind kind, bool mayHaveBeenBilled)
    {
        var handler = new StubHandler(_ => Json(status, body + " " + Key));
        AiProviderException exception = await Assert.ThrowsAsync<AiProviderException>(() =>
            Provider(handler).CompleteAsync(Requests.Simple(), Profiles.External(), CancellationToken.None));
        Assert.Equal(kind, exception.Kind);
        Assert.Equal(mayHaveBeenBilled, exception.MayHaveBeenBilled);
        Assert.DoesNotContain(Key, exception.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("content_filter", AiFailureKind.Rejected)]
    [InlineData("insufficient_system_resource", AiFailureKind.Unavailable)]
    public async Task UnusableFinishReasonsFail(string finishReason, AiFailureKind kind)
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, $"{{\"choices\":[{{\"message\":{{\"content\":\"partial\"}},\"finish_reason\":\"{finishReason}\"}}]}}"));
        AiProviderException exception = await Assert.ThrowsAsync<AiProviderException>(() =>
            Provider(handler).CompleteAsync(Requests.Simple(), Profiles.External(), CancellationToken.None));
        Assert.Equal(kind, exception.Kind);
    }

    [Fact]
    public async Task LengthFinishReasonIsReportedAsTruncated()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, "{\"choices\":[{\"message\":{\"content\":\"{\\\"a\\\"\"},\"finish_reason\":\"length\"}]}"));
        Assert.True((await Provider(handler).CompleteAsync(Requests.Simple(), Profiles.External(), CancellationToken.None)).Truncated);
    }

    [Fact]
    public async Task AMissingKeyFailsWithoutAnyHttpRequest()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, "{}"));
        AiProviderException exception = await Assert.ThrowsAsync<AiProviderException>(() =>
            Provider(handler, key: "").CompleteAsync(Requests.Simple(), Profiles.External(), CancellationToken.None));
        Assert.Equal(AiFailureKind.NotConfigured, exception.Kind);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ConnectionFailuresBeforeSendingAreNotBilled()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused"));
        AiProviderException exception = await Assert.ThrowsAsync<AiProviderException>(() =>
            Provider(handler).CompleteAsync(Requests.Simple(), Profiles.External(), CancellationToken.None));
        Assert.Equal(AiFailureKind.Unavailable, exception.Kind);
        Assert.False(exception.MayHaveBeenBilled);
    }

    [Fact]
    public async Task TheLocalProfileIsRefusedByTheExternalProvider()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, "{}"));
        await Assert.ThrowsAsync<AiProviderException>(() => Provider(handler).CompleteAsync(Requests.Simple(), Profiles.Local(), CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ProbeReportsAuthenticationModelAndBalance()
    {
        var handler = new StubHandler(r => r.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.Ordinal)
            ? Json(HttpStatusCode.OK, "{\"object\":\"list\",\"data\":[{\"id\":\"deepseek-flash\"},{\"id\":\"deepseek-v4-pro\"}]}")
            : Json(HttpStatusCode.OK, "{\"is_available\":true,\"balance_infos\":[{\"currency\":\"USD\",\"total_balance\":\"4.20\",\"granted_balance\":\"0.00\",\"topped_up_balance\":\"4.20\"}]}"));
        DeepSeekProbeResult result = await new DeepSeekConnectionProbe(Client(handler)).CheckAsync("deepseek-flash", CancellationToken.None);
        Assert.True(result.Succeeded);
        Assert.Equal(4.20m, Assert.Single(result.Balances).TotalBalance);
        Assert.All(handler.Requests, r => Assert.Equal(HttpMethod.Get, r.Method)); // free endpoints only
    }

    [Fact]
    public async Task ProbeDistinguishesInvalidKeysInsufficientBalanceAndMissingModels()
    {
        DeepSeekProbeResult unauthorized = await new DeepSeekConnectionProbe(Client(new StubHandler(_ => Json(HttpStatusCode.Unauthorized, "{}"))))
            .CheckAsync("deepseek-flash", CancellationToken.None);
        Assert.False(unauthorized.Succeeded);
        Assert.Equal((true, false, "Unauthorized"), (unauthorized.Reachable, unauthorized.Authenticated, unauthorized.FailureKind));

        var poor = new StubHandler(r => r.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.Ordinal)
            ? Json(HttpStatusCode.OK, "{\"data\":[{\"id\":\"deepseek-flash\"}]}")
            : Json(HttpStatusCode.OK, "{\"is_available\":false,\"balance_infos\":[]}"));
        DeepSeekProbeResult insufficient = await new DeepSeekConnectionProbe(Client(poor)).CheckAsync("deepseek-flash", CancellationToken.None);
        Assert.False(insufficient.Succeeded);
        Assert.Equal("InsufficientBalance", insufficient.FailureKind);

        var other = new StubHandler(r => Json(HttpStatusCode.OK, r.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.Ordinal)
            ? "{\"data\":[{\"id\":\"deepseek-v4-pro\"}]}" : "{\"is_available\":true}"));
        DeepSeekProbeResult missing = await new DeepSeekConnectionProbe(Client(other)).CheckAsync("deepseek-flash", CancellationToken.None);
        Assert.False(missing.Succeeded);
        Assert.False(missing.ModelAvailable);

        var none = new StubHandler(_ => Json(HttpStatusCode.OK, "{}"));
        DeepSeekProbeResult unconfigured = await new DeepSeekConnectionProbe(Client(none, key: "")).CheckAsync("deepseek-flash", CancellationToken.None);
        Assert.False(unconfigured.KeyConfigured);
        Assert.Empty(none.Requests);
    }

    internal static DeepSeekClient Client(StubHandler handler, string key = Key) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://api.deepseek.test/") },
            Options.Create(new AiOptions { DeepSeek = { ApiKey = key, BaseUrl = "https://api.deepseek.test" } }));

    private static DeepSeekChatProvider Provider(StubHandler handler, string key = Key) =>
        new(Client(handler, key), NullLogger<DeepSeekChatProvider>.Instance);

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}

public sealed class GenerationSessionTests
{
    [Fact]
    public async Task LocalSessionsNeverTouchTheExternalProviderOrTheLedger()
    {
        var (local, external, ledger) = Fakes();
        IGenerationSession session = Session(Profiles.Local(), local, external, ledger);
        ChatCompletionResult result = await session.CompleteAsync(Requests.Simple(), CancellationToken.None);
        Assert.Equal("Ollama", result.Provider);
        Assert.Equal(1, local.Calls);
        Assert.Equal(0, external.Calls);
        Assert.Empty(ledger.Reservations);
    }

    [Fact]
    public async Task LocalSessionsDoNotFallBackOrSwitchProviders()
    {
        var (local, external, ledger) = Fakes();
        local.Failures.Enqueue(AiFailureKind.Unavailable);
        await Assert.ThrowsAsync<AiProviderException>(() =>
            Session(Profiles.Local(), local, external, ledger).CompleteAsync(Requests.Simple(), CancellationToken.None));
        Assert.Equal(0, external.Calls);
    }

    [Fact]
    public async Task ExternalCallsReserveTheMaximumAndRecordTheEstimatedCost()
    {
        var (local, external, ledger) = Fakes();
        IGenerationSession session = Session(Profiles.External(), local, external, ledger, runId: Guid.NewGuid());
        ChatCompletionResult result = await session.CompleteAsync(Requests.Simple(AiOperation.QueryUnderstanding), CancellationToken.None);

        Assert.Equal(GenerationProviders.DeepSeek, result.Provider);
        UsageReservation reservation = Assert.Single(ledger.Reservations);
        Assert.Equal(AiOperation.QueryUnderstanding, reservation.Operation);
        Assert.NotNull(reservation.EvaluationRunId);
        Assert.True(reservation.MaximumCostUsd > 0);
        UsageCompletion completion = Assert.Single(ledger.Completions);
        Assert.True(completion.Succeeded);
        Assert.True(completion.EstimatedCostUsd <= reservation.MaximumCostUsd);
        Assert.Equal(0, local.Calls);
    }

    [Fact]
    public async Task TransientFailuresAreRetriedAndEveryAttemptIsRecorded()
    {
        var (local, external, ledger) = Fakes();
        external.Failures.Enqueue(AiFailureKind.RateLimited);
        ChatCompletionResult result = await Session(Profiles.External(), local, external, ledger).CompleteAsync(Requests.Simple(), CancellationToken.None);
        Assert.Equal("ok", result.Content);
        Assert.Equal(2, external.Calls);
        Assert.Equal([1, 2], ledger.Reservations.Select(r => r.Attempt));
        Assert.Equal([false, true], ledger.Completions.Select(c => c.Succeeded));
    }

    [Theory]
    [InlineData(AiFailureKind.Unauthorized)]
    [InlineData(AiFailureKind.InsufficientBalance)]
    [InlineData(AiFailureKind.Rejected)]
    public async Task PermanentFailuresAreNotRetried(AiFailureKind kind)
    {
        var (local, external, ledger) = Fakes();
        external.Failures.Enqueue(kind);
        AiProviderException exception = await Assert.ThrowsAsync<AiProviderException>(() =>
            Session(Profiles.External(), local, external, ledger).CompleteAsync(Requests.Simple(), CancellationToken.None));
        Assert.Equal(kind, exception.Kind);
        Assert.Equal(1, external.Calls);
        Assert.Equal(0, local.Calls);
    }

    [Fact]
    public async Task RetriesAreBounded()
    {
        var (local, external, ledger) = Fakes();
        for (int i = 0; i < 5; i++)
        {
            external.Failures.Enqueue(AiFailureKind.Unavailable);
        }

        await Assert.ThrowsAsync<AiProviderException>(() => Session(Profiles.External(), local, external, ledger).CompleteAsync(Requests.Simple(), CancellationToken.None));
        Assert.Equal(2, external.Calls); // MaximumRetries = 1
    }

    [Fact]
    public async Task AnExhaustedBudgetStopsTheRequestBeforeItIsSent()
    {
        var (local, external, ledger) = Fakes();
        ledger.RemainingUsd = 0m;
        AiProviderException exception = await Assert.ThrowsAsync<AiProviderException>(() =>
            Session(Profiles.External(), local, external, ledger).CompleteAsync(Requests.Simple(), CancellationToken.None));
        Assert.Equal(AiFailureKind.BudgetExhausted, exception.Kind);
        Assert.Equal(0, external.Calls);
    }

    [Fact]
    public async Task FallbackSwitchesThisSessionToTheLocalProviderAndSaysSo()
    {
        var (local, external, ledger) = Fakes();
        external.Failures.Enqueue(AiFailureKind.InsufficientBalance);
        IGenerationSession session = Session(Profiles.External(fallback: true), local, external, ledger);
        ChatCompletionResult first = await session.CompleteAsync(Requests.Simple(), CancellationToken.None);
        ChatCompletionResult second = await session.CompleteAsync(Requests.Simple(), CancellationToken.None);

        Assert.Equal(("Ollama", true), (first.Provider, first.Fallback));
        Assert.Equal(("Ollama", true), (second.Provider, second.Fallback));
        Assert.True(session.FellBack);
        Assert.Equal(GenerationProviders.DeepSeek, session.RequestedProfile.Provider);
        Assert.Equal("Ollama", session.Profile.Provider);
        Assert.Equal(1, external.Calls); // sticky: the second call goes straight to the local provider
    }

    [Fact]
    public async Task FallbackDoesNotHideInvalidRequests()
    {
        var (local, external, ledger) = Fakes();
        external.Failures.Enqueue(AiFailureKind.Rejected);
        await Assert.ThrowsAsync<AiProviderException>(() =>
            Session(Profiles.External(fallback: true), local, external, ledger).CompleteAsync(Requests.Simple(), CancellationToken.None));
        Assert.Equal(0, local.Calls);
    }

    [Fact]
    public async Task BlankContentIsRetriedOnce()
    {
        var (local, external, ledger) = Fakes();
        external.Blanks = 1;
        ChatCompletionResult result = await Session(Profiles.External(), local, external, ledger).CompleteAsync(Requests.Simple(), CancellationToken.None);
        Assert.Equal("ok", result.Content);
        Assert.Equal(2, external.Calls);

        var (local2, external2, ledger2) = Fakes();
        external2.Blanks = 5;
        AiProviderException exception = await Assert.ThrowsAsync<AiProviderException>(() =>
            Session(Profiles.External(), local2, external2, ledger2).CompleteAsync(Requests.Simple(), CancellationToken.None));
        Assert.Equal(AiFailureKind.InvalidResponse, exception.Kind);
        Assert.Equal(2, external2.Calls);
    }

    [Fact]
    public async Task CancellationKeepsTheReservationCounted()
    {
        var (local, external, ledger) = Fakes();
        using var cancellation = new CancellationTokenSource();
        external.OnCall = () => cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Session(Profiles.External(), local, external, ledger).CompleteAsync(Requests.Simple(), cancellation.Token));
        UsageCompletion completion = Assert.Single(ledger.Completions);
        Assert.False(completion.Succeeded);
        Assert.True(completion.MayHaveBeenBilled);
        Assert.Equal("Cancelled", completion.FailureKind);
    }

    private static (FakeProvider Local, FakeProvider External, FakeLedger Ledger) Fakes() =>
        (new FakeProvider("Ollama"), new FakeProvider(GenerationProviders.DeepSeek), new FakeLedger());

    private static IGenerationSession Session(GenerationProfile profile, FakeProvider local, FakeProvider external, FakeLedger ledger, Guid? runId = null) =>
        new GenerationSession(profile, Profiles.Local(), new ProviderPricing(0.006m, 0.003m, 0.30m, 0.15m, 1.20m, 0.60m, true), [local, external], ledger,
            new DeepSeekOptions { MaximumRetries = 1, RetryBaseDelayMilliseconds = 1 }, runId, TimeProvider.System, NullLogger.Instance);

    private sealed class FakeProvider(string name) : IGenerationProvider
    {
        public string Name => name;
        public int Calls { get; private set; }
        public Queue<AiFailureKind> Failures { get; } = new();
        public int Blanks { get; set; }
        public Action? OnCall { get; set; }

        public Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, GenerationProfile profile, CancellationToken cancellationToken)
        {
            Assert.Equal(name, profile.Provider); // each provider only ever receives its own profile
            Calls++;
            OnCall?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (Failures.TryDequeue(out AiFailureKind kind))
            {
                throw new AiProviderException(kind, "simulated " + kind);
            }

            string content = Blanks-- > 0 ? " " : "ok";
            return Task.FromResult(new ChatCompletionResult(content, 100, 20, profile.Model, false, TimeSpan.FromMilliseconds(5), null, 60, 40));
        }
    }

    private sealed class FakeLedger : IAiUsageLedger
    {
        public decimal RemainingUsd { get; set; } = 5m;
        public List<UsageReservation> Reservations { get; } = [];
        public List<UsageCompletion> Completions { get; } = [];

        public Task<Guid> ReserveAsync(UsageReservation reservation, CancellationToken cancellationToken)
        {
            if (reservation.MaximumCostUsd > RemainingUsd)
            {
                throw new AiProviderException(AiFailureKind.BudgetExhausted, "budget");
            }

            Reservations.Add(reservation);
            return Task.FromResult(Guid.NewGuid());
        }

        public Task CompleteAsync(Guid reservationId, UsageCompletion completion)
        {
            Completions.Add(completion);
            return Task.CompletedTask;
        }

        public Task<BudgetState> GetBudgetAsync(CancellationToken cancellationToken) => Task.FromResult(new BudgetState(5m, 5m - RemainingUsd, 0m));
    }
}

internal static class Profiles
{
    public static GenerationProfile Local() =>
        new(AiOperatingMode.Local, "Ollama", "gemma4:e4b-it-qat", 16384, 2048, 120, false, 0.1, false, false, false);

    public static GenerationProfile External(bool thinking = false, int maximumOutputTokens = 4096, bool fallback = false) =>
        new(AiOperatingMode.Hybrid, GenerationProviders.DeepSeek, "deepseek-flash", 65536, maximumOutputTokens, 120, thinking, 0.1, fallback, true, false);
}

internal static class Requests
{
    public static ChatCompletionRequest Simple(AiOperation operation = AiOperation.AnswerGeneration, int maximumOutputTokens = 800) =>
        new("You answer from evidence only.", [new ChatTurn(ChatRole.User, "What is the minimum password length?")], null, maximumOutputTokens, operation);
}

internal sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        return Task.FromResult(respond(request));
    }
}
