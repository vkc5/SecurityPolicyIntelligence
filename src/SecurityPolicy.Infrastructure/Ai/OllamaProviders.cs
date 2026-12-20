using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Ai;

namespace SecurityPolicy.Infrastructure.Ai;

/// <summary>
/// HTTP transport to a local Ollama runtime. Bounded retries with exponential back-off and jitter for 429, 5xx,
/// timeouts and connection failures; every failure surfaces as an <see cref="AiProviderException"/> with a safe
/// message (no response bodies, prompts, endpoints or stack details). Request bodies are never logged.
/// </summary>
public sealed class OllamaClient(HttpClient http, IOptions<AiOptions> options, ILogger<OllamaClient> logger)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public async Task<T> PostAsync<T>(string path, object body, TimeSpan timeout, string operation, CancellationToken cancellationToken)
    {
        OllamaEndpointOptions endpoint = options.Value.Ollama;
        int attempt = 0;
        while (true)
        {
            attempt++;
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);
            AiProviderException failure;
            try
            {
                using HttpResponseMessage response = await http.PostAsJsonAsync(path, body, Json, timeoutSource.Token);
                if (response.IsSuccessStatusCode)
                {
                    T? value;
                    try
                    {
                        value = await response.Content.ReadFromJsonAsync<T>(Json, timeoutSource.Token);
                    }
                    catch (JsonException exception)
                    {
                        throw new AiProviderException(AiFailureKind.InvalidResponse, $"The AI runtime returned an unreadable {operation} response.", exception);
                    }

                    return value ?? throw new AiProviderException(AiFailureKind.InvalidResponse, $"The AI runtime returned an empty {operation} response.");
                }

                failure = await MapAsync(response, operation, timeoutSource.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                failure = new AiProviderException(AiFailureKind.Timeout, $"The AI runtime did not complete the {operation} request in time.");
            }
            catch (HttpRequestException exception)
            {
                failure = new AiProviderException(AiFailureKind.Unavailable, "The local AI runtime is not reachable. Check that the Ollama service is running.", exception);
            }

            if (!failure.IsTransient || attempt > endpoint.MaximumRetries)
            {
                logger.LogWarning("Ollama {Operation} failed with {FailureKind} after {Attempts} attempt(s).", operation, failure.Kind, attempt);
                throw failure;
            }

            double backoff = endpoint.RetryBaseDelayMilliseconds * Math.Pow(2, attempt - 1);
            TimeSpan delay = TimeSpan.FromMilliseconds(backoff + (backoff * 0.25 * Random.Shared.NextDouble()));
            logger.LogInformation("Ollama {Operation} attempt {Attempt} failed ({FailureKind}); retrying in {DelayMs} ms.", operation, attempt,
                failure.Kind, (int)delay.TotalMilliseconds);
            await Task.Delay(delay, cancellationToken);
        }
    }

    public async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return await http.GetFromJsonAsync<T>(path, Json, timeoutSource.Token);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return default;
        }
    }

    private static async Task<AiProviderException> MapAsync(HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        // The error text is inspected only for known categories; it is never returned or logged.
        string error = string.Empty;
        try
        {
            error = (await response.Content.ReadAsStringAsync(cancellationToken)).ToLowerInvariant();
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
        {
        }

        return response.StatusCode switch
        {
            HttpStatusCode.TooManyRequests => new AiProviderException(AiFailureKind.RateLimited, "The AI runtime is busy; the request will be retried."),
            HttpStatusCode.NotFound when error.Contains("not found", StringComparison.Ordinal) =>
                new AiProviderException(AiFailureKind.Rejected, $"The configured {operation} model is not installed in the AI runtime."),
            HttpStatusCode.BadRequest when error.Contains("context", StringComparison.Ordinal) || error.Contains("too long", StringComparison.Ordinal) ||
                                           error.Contains("exceed", StringComparison.Ordinal) =>
                new AiProviderException(AiFailureKind.InputTooLong, $"The {operation} input exceeds the model's context length."),
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                new AiProviderException(AiFailureKind.Rejected, "The AI runtime rejected the request (authorization)."),
            >= HttpStatusCode.InternalServerError => new AiProviderException(AiFailureKind.Unavailable, $"The AI runtime failed to process the {operation} request."),
            _ => new AiProviderException(AiFailureKind.Rejected, $"The AI runtime rejected the {operation} request.")
        };
    }
}

/// <summary>BGE-M3 (or another Ollama embedding model) through /api/embed. Inputs are never truncated by the runtime.</summary>
public sealed class OllamaEmbeddingProvider(OllamaClient client, IOptions<AiOptions> options) : IEmbeddingProvider
{
    public EmbeddingModelInfo Model
    {
        get
        {
            EmbeddingOptions o = options.Value.Embedding;
            return new EmbeddingModelInfo(o.Provider, o.Model, o.Dimensions, o.MaximumInputTokens, o.Space, false);
        }
    }

    public async Task<EmbeddingBatch> EmbedAsync(IReadOnlyList<string> inputs, EmbeddingPurpose purpose, CancellationToken cancellationToken)
    {
        if (inputs.Count == 0)
        {
            return new EmbeddingBatch([], 0, TimeSpan.Zero);
        }

        EmbeddingOptions o = options.Value.Embedding;
        var watch = Stopwatch.StartNew();
        EmbedResponse response = await client.PostAsync<EmbedResponse>("api/embed", new
        {
            model = o.Model,
            input = inputs,
            truncate = false,
            keep_alive = "30m",
            options = new { num_ctx = o.MaximumInputTokens }
        }, TimeSpan.FromSeconds(o.TimeoutSeconds), "embedding", cancellationToken);
        if (response.Embeddings is not { } vectors || vectors.Count != inputs.Count)
        {
            throw new AiProviderException(AiFailureKind.InvalidResponse, "The embedding response did not contain one vector per input.");
        }

        foreach (float[] vector in vectors)
        {
            if (vector.Length != o.Dimensions)
            {
                throw new AiProviderException(AiFailureKind.DimensionMismatch,
                    $"The embedding model returned {vector.Length} dimensions; {o.Dimensions} are configured.");
            }

            if (vector.Any(v => !float.IsFinite(v)))
            {
                throw new AiProviderException(AiFailureKind.InvalidResponse, "The embedding response contained invalid numbers.");
            }

            Normalize(vector);
        }

        return new EmbeddingBatch(vectors, response.PromptEvalCount, watch.Elapsed);
    }

    /// <summary>Unit length, so cosine distance is well defined and comparable across batches.</summary>
    internal static void Normalize(float[] vector)
    {
        double norm = Math.Sqrt(vector.Sum(v => (double)v * v));
        if (norm <= 0)
        {
            throw new AiProviderException(AiFailureKind.InvalidResponse, "The embedding response contained a zero vector.");
        }

        for (int i = 0; i < vector.Length; i++)
        {
            vector[i] = (float)(vector[i] / norm);
        }
    }

    private sealed record EmbedResponse(
        [property: JsonPropertyName("embeddings")] List<float[]>? Embeddings,
        [property: JsonPropertyName("prompt_eval_count")] long? PromptEvalCount);
}

/// <summary>
/// Answer generation through Ollama /api/chat with JSON-schema constrained output (non-streaming). Local only: the
/// endpoint is validated to be loopback, so this provider never sends anything off the machine.
/// </summary>
public sealed class OllamaChatProvider(OllamaClient client, ILogger<OllamaChatProvider> logger) : IGenerationProvider
{
    public string Name => AiOptions.OllamaProvider;

    public async Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, GenerationProfile profile, CancellationToken cancellationToken)
    {
        if (profile.IsExternal || profile.Provider != AiOptions.OllamaProvider)
        {
            throw new AiProviderException(AiFailureKind.NotConfigured, "The local provider received a profile for another provider.");
        }

        var o = new
        {
            profile.Model,
            profile.ContextTokens,
            profile.TimeoutSeconds,
            EnableThinking = profile.ThinkingEnabled,
            profile.Temperature
        };
        int estimated = TokenBudget.GenerationEstimate(request.SystemPrompt) + request.Messages.Sum(m => TokenBudget.GenerationEstimate(m.Content)) +
            (request.JsonSchema is null ? 0 : TokenBudget.GenerationEstimate(request.JsonSchema));
        if (estimated + request.MaximumOutputTokens > o.ContextTokens)
        {
            // Ollama would silently drop the start of the prompt (the instructions); refuse instead.
            throw new AiProviderException(AiFailureKind.ContextOverflow, "The prompt does not fit the configured context window.");
        }

        var messages = new List<object> { new { role = "system", content = request.SystemPrompt } };
        messages.AddRange(request.Messages.Select(m => new { role = m.Role == ChatRole.User ? "user" : "assistant", content = m.Content }));
        var watch = Stopwatch.StartNew();
        ChatResponse response = await client.PostAsync<ChatResponse>("api/chat", new
        {
            model = o.Model,
            messages,
            stream = false,
            think = o.EnableThinking,
            format = request.JsonSchema is null ? null : JsonNode.Parse(request.JsonSchema),
            keep_alive = "30m",
            options = new { num_ctx = o.ContextTokens, num_predict = request.MaximumOutputTokens, temperature = o.Temperature }
        }, TimeSpan.FromSeconds(o.TimeoutSeconds), "generation", cancellationToken);
        if (response.Message?.Content is not { } content)
        {
            throw new AiProviderException(AiFailureKind.InvalidResponse, "The generation response contained no message.");
        }

        if (response.PromptEvalCount is { } prompt && prompt + request.MaximumOutputTokens > o.ContextTokens)
        {
            // Counts only (never prompt text): lets operators size the context window and evidence budget.
            logger.LogWarning("Context overflow: {PromptTokens} prompt tokens + {OutputTokens} reserved output tokens > {ContextTokens} ({Messages} messages, {Characters} characters).",
                prompt, request.MaximumOutputTokens, o.ContextTokens, request.Messages.Count, request.Messages.Sum(m => m.Content.Length) + request.SystemPrompt.Length);
            throw new AiProviderException(AiFailureKind.ContextOverflow, "The prompt filled the context window; the answer was discarded.");
        }

        return new ChatCompletionResult(content, (int?)response.PromptEvalCount, (int?)response.EvalCount, o.Model,
            string.Equals(response.DoneReason, "length", StringComparison.Ordinal), watch.Elapsed);
    }

    private sealed record ChatMessage([property: JsonPropertyName("content")] string? Content);

    private sealed record ChatResponse(
        [property: JsonPropertyName("message")] ChatMessage? Message,
        [property: JsonPropertyName("done_reason")] string? DoneReason,
        [property: JsonPropertyName("prompt_eval_count")] long? PromptEvalCount,
        [property: JsonPropertyName("eval_count")] long? EvalCount);
}

/// <summary>Checks that the runtime answers and that the configured models are installed (sends no content).</summary>
public sealed class OllamaHealthProbe(OllamaClient client, IOptions<AiOptions> options) : IAiHealthProbe
{
    public Task<AiProviderHealth> CheckEmbeddingAsync(CancellationToken cancellationToken) =>
        CheckAsync(options.Value.Embedding.Model, cancellationToken);

    public Task<AiProviderHealth> CheckGenerationAsync(CancellationToken cancellationToken) =>
        CheckAsync(options.Value.Generation.Model, cancellationToken);

    private async Task<AiProviderHealth> CheckAsync(string model, CancellationToken cancellationToken)
    {
        TagsResponse? tags = await client.GetAsync<TagsResponse>("api/tags", cancellationToken);
        if (tags?.Models is null)
        {
            return new AiProviderHealth(false, false, "The local AI runtime (Ollama) is not reachable.");
        }

        string wanted = model.Contains(':', StringComparison.Ordinal) ? model : model + ":latest";
        bool installed = tags.Models.Any(m => string.Equals(m.Name, wanted, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(m.Name, model, StringComparison.OrdinalIgnoreCase));
        return new AiProviderHealth(true, installed, installed ? "Ready." : "The model is not installed. Run scripts\\Initialize-LocalAi.ps1.");
    }

    private sealed record TagModel([property: JsonPropertyName("name")] string? Name);

    private sealed record TagsResponse([property: JsonPropertyName("models")] List<TagModel>? Models);
}
