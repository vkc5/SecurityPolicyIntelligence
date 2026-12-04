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
    ContextOverflow
}

public sealed class AiProviderException(AiFailureKind kind, string safeMessage, Exception? inner = null)
    : Exception(safeMessage, inner)
{
    public AiFailureKind Kind { get; } = kind;

    public bool IsTransient => Kind is AiFailureKind.Unavailable or AiFailureKind.RateLimited or AiFailureKind.Timeout;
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
public sealed record ChatCompletionRequest(string SystemPrompt, IReadOnlyList<ChatTurn> Messages, string? JsonSchema, int MaximumOutputTokens);

/// <param name="Truncated">The output hit the token limit (the JSON is then usually incomplete).</param>
public sealed record ChatCompletionResult(string Content, int? PromptTokens, int? CompletionTokens, string Model, bool Truncated, TimeSpan Duration);

public sealed record GenerationModelInfo(string Provider, string Model, int ContextTokens, bool IsTestProvider);

/// <summary>Answer generation, independent of vendor. The provider never receives tools or database access.</summary>
public interface IChatCompletionProvider
{
    GenerationModelInfo Model { get; }

    Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken cancellationToken);
}

public sealed record AiProviderHealth(bool Reachable, bool ModelInstalled, string Message);

/// <summary>Cheap availability probe (no document content is sent).</summary>
public interface IAiHealthProbe
{
    Task<AiProviderHealth> CheckEmbeddingAsync(CancellationToken cancellationToken);
    Task<AiProviderHealth> CheckGenerationAsync(CancellationToken cancellationToken);
}
