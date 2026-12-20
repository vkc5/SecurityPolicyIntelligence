namespace SecurityPolicy.Application.Ai;

/// <summary>Sanitized provider failure kinds; messages never contain provider payloads, endpoints or credentials.</summary>
public enum AiFailureKind
{
    Disabled,
    Unavailable,
    RateLimited,
    Timeout,
    Rejected,
    InvalidResponse,
    DimensionMismatch,
    InputTooLong,
    ContextOverflow,

    /// <summary>The external provider rejected the API key (HTTP 401/403).</summary>
    Unauthorized,

    /// <summary>The external provider account has no balance left (DeepSeek HTTP 402).</summary>
    InsufficientBalance,

    /// <summary>The application spending limit would be exceeded; the request was not sent.</summary>
    BudgetExhausted,

    /// <summary>The provider is not configured (for example no API key).</summary>
    NotConfigured
}

public sealed class AiProviderException(AiFailureKind kind, string safeMessage, Exception? inner = null, bool mayHaveBeenBilled = false)
    : Exception(safeMessage, inner)
{
    public AiFailureKind Kind { get; } = kind;

    /// <summary>The request may have reached the model before failing (timeout or broken connection after sending).</summary>
    public bool MayHaveBeenBilled { get; } = mayHaveBeenBilled;

    public bool IsTransient => Kind is AiFailureKind.Unavailable or AiFailureKind.RateLimited or AiFailureKind.Timeout;

    /// <summary>The provider cannot serve requests at all right now: retrying the same call or a fallback plan will not help.</summary>
    public bool IsOutage => Kind is AiFailureKind.Unavailable or AiFailureKind.Unauthorized or AiFailureKind.InsufficientBalance or
        AiFailureKind.BudgetExhausted or AiFailureKind.NotConfigured or AiFailureKind.Disabled;
}

public enum EmbeddingPurpose
{
    /// <summary>Stored document chunk (embedding input = context header + chunk text).</summary>
    Document,
    /// <summary>A user question at search time.</summary>
    Query
}

/// <param name="Space">provider/model/dimensions — vectors are only compared within one space.</param>
public sealed record EmbeddingModelInfo(string Provider, string Model, int Dimensions, int MaximumInputTokens, string Space, bool IsTestProvider);

/// <param name="InputTokens">Provider-reported input tokens for the whole batch; null when not reported.</param>
public sealed record EmbeddingBatch(IReadOnlyList<float[]> Vectors, long? InputTokens, TimeSpan Duration);

/// <summary>Embedding generation, independent of vendor. Implementations validate count and dimensions of the response.</summary>
public interface IEmbeddingProvider
{
    EmbeddingModelInfo Model { get; }

    Task<EmbeddingBatch> EmbedAsync(IReadOnlyList<string> inputs, EmbeddingPurpose purpose, CancellationToken cancellationToken);
}

public enum ChatRole
{
    User,
    Assistant
}

public sealed record ChatTurn(ChatRole Role, string Content);

/// <param name="JsonSchema">JSON schema the response must follow (structured output); null for free text.</param>
/// <param name="Operation">Which generation step this is (usage accounting; metadata only).</param>
public sealed record ChatCompletionRequest(string SystemPrompt, IReadOnlyList<ChatTurn> Messages, string? JsonSchema, int MaximumOutputTokens,
    Domain.Ai.AiOperation Operation = Domain.Ai.AiOperation.AnswerGeneration);

/// <param name="Truncated">The output hit the token limit (the JSON is then usually incomplete).</param>
/// <param name="Provider">Provider that produced the result (set by the generation session).</param>
/// <param name="CacheHitTokens">Prompt tokens served from the provider's context cache (DeepSeek), when reported.</param>
/// <param name="ReasoningTokens">Reasoning tokens (thinking mode), when reported. Reasoning text itself is never kept.</param>
public sealed record ChatCompletionResult(string Content, int? PromptTokens, int? CompletionTokens, string Model, bool Truncated, TimeSpan Duration,
    string? Provider = null, int? CacheHitTokens = null, int? CacheMissTokens = null, int? ReasoningTokens = null, bool Fallback = false);

public sealed record GenerationModelInfo(string Provider, string Model, int ContextTokens, bool IsTestProvider);

/// <summary>
/// Text generation for one logical operation, independent of vendor: the generation session of the hybrid AI
/// enhancement implements it with one captured <see cref="GenerationProfile"/>. Providers never receive tools or
/// database access.
/// </summary>
public interface IChatCompletionProvider
{
    GenerationModelInfo Model { get; }

    Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// One concrete generation backend (Ollama, DeepSeek, the test provider). Provider-specific request formats and
/// response handling stay inside the implementation; the profile carries the settings captured for the operation.
/// External providers perform exactly one HTTP attempt per call — retries and budget accounting are done by the
/// generation session, so every billable attempt is reserved and recorded.
/// </summary>
public interface IGenerationProvider
{
    /// <summary>Provider name as used in profiles: Ollama, DeepSeek or Test.</summary>
    string Name { get; }

    Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, GenerationProfile profile, CancellationToken cancellationToken);
}

public sealed record AiProviderHealth(bool Reachable, bool ModelInstalled, string Message);

/// <summary>Cheap availability probe (no document content is sent).</summary>
public interface IAiHealthProbe
{
    Task<AiProviderHealth> CheckEmbeddingAsync(CancellationToken cancellationToken);
    Task<AiProviderHealth> CheckGenerationAsync(CancellationToken cancellationToken);
}
