using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Ai;

namespace SecurityPolicy.Infrastructure.Ai;

/// <summary>
/// HTTP transport to the DeepSeek API (OpenAI-compatible, https://api.deepseek.com). One attempt per call: retries and
/// spending accounting belong to the generation session. The API key is read from configuration (User Secrets or the
/// <c>Ai__DeepSeek__ApiKey</c> environment variable), attached per request, and never logged, returned or put in an
/// exception message. Error bodies are inspected for categories only and never surfaced.
/// </summary>
public sealed class DeepSeekClient(HttpClient http, IOptions<AiOptions> options)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public bool IsConfigured => !string.IsNullOrWhiteSpace(options.Value.DeepSeek.ApiKey);

    public async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!IsConfigured)
        {
            throw new AiProviderException(AiFailureKind.NotConfigured, "The DeepSeek API key is not configured.");
        }

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        using var message = new HttpRequestMessage(method, path);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Value.DeepSeek.ApiKey);
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            message.Content = JsonContent.Create(body, options: Json);
        }

        bool sent = false;
        try
        {
            using HttpResponseMessage response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeoutSource.Token);
            sent = true;
            if (!response.IsSuccessStatusCode)
            {
                throw await MapAsync(response, timeoutSource.Token);
            }

            try
            {
                // Non-streaming responses may start with keep-alive blank lines; the JSON reader skips whitespace.
                T? value = await response.Content.ReadFromJsonAsync<T>(Json, timeoutSource.Token);
                return value ?? throw new AiProviderException(AiFailureKind.InvalidResponse, "The AI service returned an empty response.");
            }
            catch (JsonException exception)
            {
                throw new AiProviderException(AiFailureKind.InvalidResponse, "The AI service returned an unreadable response.", exception, mayHaveBeenBilled: true);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AiProviderException(AiFailureKind.Timeout, "The AI service did not answer in time.", mayHaveBeenBilled: true);
        }
        catch (HttpRequestException exception)
        {
            // Connection, DNS or TLS failures happen before the request reaches the service; a broken response may not.
            bool beforeSending = !sent && exception.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or
                HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError;
            throw new AiProviderException(AiFailureKind.Unavailable, "The external AI service (DeepSeek) is not reachable.", exception,
                mayHaveBeenBilled: !beforeSending);
        }
    }

    internal static async Task<AiProviderException> MapAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        string error = string.Empty;
        try
        {
            error = (await response.Content.ReadAsStringAsync(cancellationToken)).ToLowerInvariant();
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
        {
        }

        return (int)response.StatusCode switch
        {
            401 or 403 => new AiProviderException(AiFailureKind.Unauthorized, "DeepSeek rejected the API key (authentication failed)."),
            402 => new AiProviderException(AiFailureKind.InsufficientBalance, "The DeepSeek account has insufficient balance."),
            429 => new AiProviderException(AiFailureKind.RateLimited, "DeepSeek is rate limiting requests."),
            400 when error.Contains("context", StringComparison.Ordinal) || error.Contains("too long", StringComparison.Ordinal) =>
                new AiProviderException(AiFailureKind.InputTooLong, "The request exceeds the model's context length."),
            400 or 422 => new AiProviderException(AiFailureKind.Rejected, "DeepSeek rejected the request (invalid format or parameters)."),
            404 => new AiProviderException(AiFailureKind.Rejected, "DeepSeek did not recognise the request or model."),
            504 or 408 => new AiProviderException(AiFailureKind.Timeout, "DeepSeek did not complete the request in time.", mayHaveBeenBilled: true),
            >= 500 => new AiProviderException(AiFailureKind.Unavailable, "DeepSeek is temporarily unavailable."),
            _ => new AiProviderException(AiFailureKind.Rejected, "DeepSeek rejected the request.")
        };
    }
}

/// <summary>
/// Text generation with DeepSeek chat completions (non-streaming). Thinking mode is always sent explicitly (DeepSeek
/// enables it by default). DeepSeek has no JSON-schema mode: structured steps use <c>response_format: json_object</c>
/// and the schema is added to the system prompt (documented provider-specific adjustment). Reasoning text is never
/// returned, stored or logged — only its token count.
/// </summary>
public sealed class DeepSeekChatProvider(DeepSeekClient client, ILogger<DeepSeekChatProvider> logger) : IGenerationProvider
{
    public const string SchemaInstruction =
        "\n\nOutput format: respond with a single json object only (no markdown, no code fences, no text outside the object) " +
        "that conforms to this JSON schema:\n";

    public string Name => GenerationProviders.DeepSeek;

    public async Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, GenerationProfile profile, CancellationToken cancellationToken)
    {
        if (!profile.IsExternal || profile.Provider != GenerationProviders.DeepSeek)
        {
            throw new AiProviderException(AiFailureKind.NotConfigured, "The external provider received a profile for another provider.");
        }

        object body = BuildRequest(request, profile);
        var watch = Stopwatch.StartNew();
        ChatResponse response = await client.SendAsync<ChatResponse>(HttpMethod.Post, "chat/completions", body, TimeSpan.FromSeconds(profile.TimeoutSeconds),
            cancellationToken);
        Choice? choice = response.Choices is { Count: > 0 } choices ? choices[0] : null;
        if (choice is null)
        {
            throw new AiProviderException(AiFailureKind.InvalidResponse, "The AI service returned no answer.", mayHaveBeenBilled: true);
        }

        switch (choice.FinishReason)
        {
            case "content_filter":
                throw new AiProviderException(AiFailureKind.Rejected, "The AI service declined to answer (content filter).", mayHaveBeenBilled: true);
            case "insufficient_system_resource" or "aborted":
                throw new AiProviderException(AiFailureKind.Unavailable, "The AI service could not complete the answer.", mayHaveBeenBilled: true);
        }

        Usage? usage = response.Usage;
        if (usage is null)
        {
            logger.LogWarning("DeepSeek returned no usage figures; the reserved maximum cost is recorded.");
        }

        return new ChatCompletionResult(choice.Message?.Content ?? string.Empty, usage?.PromptTokens, usage?.CompletionTokens,
            string.IsNullOrWhiteSpace(response.Model) ? profile.Model : response.Model!, string.Equals(choice.FinishReason, "length", StringComparison.Ordinal),
            watch.Elapsed, GenerationProviders.DeepSeek, usage?.PromptCacheHitTokens, usage?.PromptCacheMissTokens, usage?.CompletionTokensDetails?.ReasoningTokens);
    }

    /// <summary>The request body (public for tests: proves what is and is not sent).</summary>
    public static Dictionary<string, object?> BuildRequest(ChatCompletionRequest request, GenerationProfile profile)
    {
        string system = request.JsonSchema is null ? request.SystemPrompt : request.SystemPrompt + SchemaInstruction + request.JsonSchema;
        var messages = new List<Dictionary<string, string>> { new() { ["role"] = "system", ["content"] = system } };
        messages.AddRange(request.Messages.Select(m => new Dictionary<string, string>
        {
            ["role"] = m.Role == ChatRole.User ? "user" : "assistant",
            ["content"] = m.Content
        }));
        var body = new Dictionary<string, object?>
        {
            ["model"] = profile.Model,
            ["messages"] = messages,
            ["max_tokens"] = GenerationLimits.ExternalMaxTokens(request, profile),
            ["stream"] = false,
            ["thinking"] = new Dictionary<string, string> { ["type"] = profile.ThinkingEnabled ? "enabled" : "disabled" }
        };
        if (request.JsonSchema is not null)
        {
            body["response_format"] = new Dictionary<string, string> { ["type"] = "json_object" };
        }

        if (!profile.ThinkingEnabled)
        {
            // Temperature has no effect in thinking mode (documented), so it is only sent without thinking.
            body["temperature"] = profile.Temperature;
        }

        return body;
    }

    private sealed record ChatResponse(
        [property: JsonPropertyName("model")] string? Model,
        [property: JsonPropertyName("choices")] List<Choice>? Choices,
        [property: JsonPropertyName("usage")] Usage? Usage);

    private sealed record Choice(
        [property: JsonPropertyName("message")] ResponseMessage? Message,
        [property: JsonPropertyName("finish_reason")] string? FinishReason);

    // reasoning_content is deliberately not mapped: chain-of-thought is never kept or shown.
    private sealed record ResponseMessage([property: JsonPropertyName("content")] string? Content);

    private sealed record Usage(
        [property: JsonPropertyName("prompt_tokens")] int? PromptTokens,
        [property: JsonPropertyName("completion_tokens")] int? CompletionTokens,
        [property: JsonPropertyName("prompt_cache_hit_tokens")] int? PromptCacheHitTokens,
        [property: JsonPropertyName("prompt_cache_miss_tokens")] int? PromptCacheMissTokens,
        [property: JsonPropertyName("completion_tokens_details")] CompletionDetails? CompletionTokensDetails);

    private sealed record CompletionDetails([property: JsonPropertyName("reasoning_tokens")] int? ReasoningTokens);
}

/// <summary>
/// Free DeepSeek checks (no tokens are generated): <c>GET /models</c> proves the key is accepted and the model exists;
/// <c>GET /user/balance</c> reports whether the account balance is sufficient. Never reports success from the
/// presence of a key alone.
/// </summary>
public sealed class DeepSeekConnectionProbe(DeepSeekClient client) : IDeepSeekProbe
{
    public async Task<DeepSeekProbeResult> CheckAsync(string model, CancellationToken cancellationToken)
    {
        if (!client.IsConfigured)
        {
            return new DeepSeekProbeResult(false, false, false, false, null, [], "NotConfigured",
                "The DeepSeek API key is not configured. Set it with User Secrets or the Ai__DeepSeek__ApiKey environment variable.");
        }

        ModelList models;
        try
        {
            models = await client.SendAsync<ModelList>(HttpMethod.Get, "models", null, TimeSpan.FromSeconds(15), cancellationToken);
        }
        catch (AiProviderException exception)
        {
            return new DeepSeekProbeResult(true, exception.Kind != AiFailureKind.Unavailable && exception.Kind != AiFailureKind.Timeout, false, false, null, [],
                exception.Kind.ToString(), exception.Message);
        }

        bool modelAvailable = models.Data?.Any(m => string.Equals(m.Id, model, StringComparison.Ordinal)) == true;
        BalanceResponse? balance = null;
        string? balanceProblem = null;
        try
        {
            balance = await client.SendAsync<BalanceResponse>(HttpMethod.Get, "user/balance", null, TimeSpan.FromSeconds(15), cancellationToken);
        }
        catch (AiProviderException exception)
        {
            balanceProblem = exception.Message;
        }

        List<AccountBalance> balances = balance?.BalanceInfos?.Select(b => new AccountBalance(b.Currency ?? "?",
            decimal.TryParse(b.TotalBalance, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal total) ? total : null,
            decimal.TryParse(b.ToppedUpBalance, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal topped) ? topped : null,
            decimal.TryParse(b.GrantedBalance, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal granted) ? granted : null)).ToList() ?? [];
        bool? sufficient = balance?.IsAvailable;
        string? failure = !modelAvailable ? "ModelUnavailable" : sufficient == false ? nameof(AiFailureKind.InsufficientBalance) : null;
        string message = !modelAvailable
            ? $"Authenticated, but the model '{model}' is not offered to this account."
            : sufficient == false
                ? "Authenticated and the model is available, but the account balance is insufficient."
                : balanceProblem is not null
                    ? "Authenticated and the model is available. The balance could not be read."
                    : "Connected: the API key is accepted, the model is available and the balance is sufficient.";
        return new DeepSeekProbeResult(true, true, true, modelAvailable, sufficient, balances, failure, message);
    }

    private sealed record ModelList([property: JsonPropertyName("data")] List<ModelEntry>? Data);

    private sealed record ModelEntry([property: JsonPropertyName("id")] string? Id);

    private sealed record BalanceResponse(
        [property: JsonPropertyName("is_available")] bool? IsAvailable,
        [property: JsonPropertyName("balance_infos")] List<BalanceInfo>? BalanceInfos);

    private sealed record BalanceInfo(
        [property: JsonPropertyName("currency")] string? Currency,
        [property: JsonPropertyName("total_balance")] string? TotalBalance,
        [property: JsonPropertyName("granted_balance")] string? GrantedBalance,
        [property: JsonPropertyName("topped_up_balance")] string? ToppedUpBalance);
}
