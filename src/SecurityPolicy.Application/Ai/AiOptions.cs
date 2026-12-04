using System.Globalization;
using Microsoft.Extensions.Options;

namespace SecurityPolicy.Application.Ai;

/// <summary>
/// AI configuration (section "Ai"). Defaults describe the local deployment chosen for Phase 4: BGE-M3 embeddings and
/// an Ollama generation model on the same machine. No credentials are needed for local providers; a future hosted
/// provider would read its key from User Secrets or environment variables only (never appsettings).
/// See docs/development/ai-configuration.md.
/// </summary>
public sealed class AiOptions
{
    public const string SectionName = "Ai";
    public const string OllamaProvider = "Ollama";
    public const string TestProvider = "Test";

    /// <summary>Master switch. When false the assistant and indexing are off and the rest of the application is unaffected.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Allows the deterministic test providers. They are for automated tests only; answers they produce are flagged
    /// as test output and never presented as real AI results.
    /// </summary>
    public bool AllowTestProviders { get; set; }

    public OllamaEndpointOptions Ollama { get; set; } = new();
    public EmbeddingOptions Embedding { get; set; } = new();
    public GenerationOptions Generation { get; set; } = new();
    public IndexingOptions Indexing { get; set; } = new();
    public RetrievalOptions Retrieval { get; set; } = new();
    public AssistantOptions Assistant { get; set; } = new();
}

public sealed class OllamaEndpointOptions
{
    public string BaseUrl { get; set; } = "http://127.0.0.1:11434";

    /// <summary>
    /// Local-only by default: the endpoint must be a loopback address so document text never leaves the machine. Set
    /// true only for a deliberately deployed private AI server (documented risk acceptance).
    /// </summary>
    public bool AllowNonLoopbackEndpoint { get; set; }

    public int MaximumRetries { get; set; } = 3;
    public int RetryBaseDelayMilliseconds { get; set; } = 500;
}

public sealed class EmbeddingOptions
{
    public string Provider { get; set; } = AiOptions.OllamaProvider;
    public string Model { get; set; } = "bge-m3";
    public int Dimensions { get; set; } = 1024;

    /// <summary>The model's input limit in its own tokens (BGE-M3: 8,192).</summary>
    public int MaximumInputTokens { get; set; } = 8192;

    public int BatchSize { get; set; } = 16;
    public int TimeoutSeconds { get; set; } = 120;

    /// <summary>Identifies the vector space: vectors with different spaces are never compared.</summary>
    public string Space => string.Create(CultureInfo.InvariantCulture, $"{Provider.ToLowerInvariant()}/{Model}/{Dimensions}");
}

public sealed class GenerationOptions
{
    public string Provider { get; set; } = AiOptions.OllamaProvider;
    public string Model { get; set; } = "gemma4:e4b-it-qat";

    /// <summary>Context window requested from the runtime (prompt + answer). Bounded by VRAM; see ai-configuration.md.</summary>
    public int ContextTokens { get; set; } = 16384;

    public int MaximumOutputTokens { get; set; } = 1536;
    public int TimeoutSeconds { get; set; } = 180;

    /// <summary>Lets reasoning models think before answering (slower, sometimes more accurate). Off by default.</summary>
    public bool EnableThinking { get; set; }

    /// <summary>Sampling temperature. 0 gives the most repeatable grounded answers.</summary>
    public double Temperature { get; set; }
}

public sealed class IndexingOptions
{
    /// <summary>Runs the background indexing worker in the API host. Jobs stay queued when false.</summary>
    public bool WorkerEnabled { get; set; } = true;

    /// <summary>Creates an embedding job in the same transaction that publishes a processing result.</summary>
    public bool AutoIndexPublishedResults { get; set; } = true;

    public int PollIntervalSeconds { get; set; } = 5;
    public int LeaseDurationSeconds { get; set; } = 180;
    public int MaximumAttempts { get; set; } = 5;
    public int RetryDelaySeconds { get; set; } = 30;
    public int MaximumConcurrentJobs { get; set; } = 1;
    public int BatchMaximumSize { get; set; } = 500;

    public TimeSpan RetryDelayFor(int attempt) =>
        TimeSpan.FromSeconds(Math.Min(3600, (long)RetryDelaySeconds * (1L << Math.Clamp(attempt - 1, 0, 6))));
}

public sealed class RetrievalOptions
{
    public int SemanticCandidates { get; set; } = 40;
    public int LexicalCandidates { get; set; } = 40;
    public int IdentifierCandidates { get; set; } = 20;

    /// <summary>Reciprocal Rank Fusion constant k (score = weight / (k + rank)).</summary>
    public int FusionK { get; set; } = 60;

    public double SemanticWeight { get; set; } = 1.0;
    public double LexicalWeight { get; set; } = 1.0;
    public double IdentifierWeight { get; set; } = 1.5;

    /// <summary>
    /// Chunks that are the definitive section of an identifier named in the question (e.g. the "AC-2 …" section, or
    /// "(13) …" inside AC-2 for AC-2(13)) placed first, at most this many. Mentions in tables or cross-references are
    /// not pinned. 0 disables the rule.
    /// </summary>
    public int PinnedIdentifierMatches { get; set; } = 3;

    /// <summary>Authorized chunk count up to which vector search scans exactly (no approximate index).</summary>
    public int ExactSearchMaximumChunks { get; set; } = 50_000;

    /// <summary>HNSW candidate list size when the approximate index is used.</summary>
    public int HnswEfSearch { get; set; } = 100;

    /// <summary>Score multiplier for contents pages and front matter unless the question asks for them.</summary>
    public double NoiseMultiplier { get; set; } = 0.35;

    public int MaximumEvidence { get; set; } = 8;
    public int ContextTokenBudget { get; set; } = 6000;
    public bool ExpandNeighbours { get; set; } = true;
    public int NeighbourExpansionTopResults { get; set; } = 3;

    /// <summary>RRF weight of the additional search queries from query understanding (the main question has weight 1).</summary>
    public double AdditionalQueryWeight { get; set; } = 0.7;

    /// <summary>Score multiplier for chunks of documents the question names (a title, identifier or understood reference).</summary>
    public double FocusBoost { get; set; } = 1.6;

    /// <summary>When the question names documents, at most this many evidence anchors come from other documents.</summary>
    public int MaximumUnfocusedEvidence { get; set; } = 2;

    /// <summary>When definitive identifier matches are pinned, at most this many other anchors are added as supporting evidence.</summary>
    public int MaximumSupportingEvidence { get; set; } = 3;

    /// <summary>Chunks cited by the answer being verified or explained that are carried into the evidence (still re-authorized).</summary>
    public int MaximumCarriedEvidence { get; set; } = 4;
}

public sealed class AssistantOptions
{
    public int QuestionMaximumLength { get; set; } = 1000;
    public int RequestsPerMinutePerUser { get; set; } = 6;
    public int MaximumConcurrentGenerations { get; set; } = 1;
    public int QueueTimeoutSeconds { get; set; } = 120;
    public int HistoryTurns { get; set; } = 3;
    public int MaximumCorrectionAttempts { get; set; } = 1;
    public int ConversationRetentionDays { get; set; } = 180;
    public int MaximumConversationsPerUser { get; set; } = 200;

    /// <summary>
    /// Runs the local model once before retrieval to interpret the message in its conversation (follow-ups, verification
    /// requests, small talk, ambiguity, document references, cross-language search queries). When false or when the
    /// model fails, a deterministic fallback is used.
    /// </summary>
    public bool QueryUnderstandingEnabled { get; set; } = true;

    public int QueryUnderstandingMaximumOutputTokens { get; set; } = 400;
}

/// <summary>Rejects unsafe or inconsistent AI settings at startup (only when AI is enabled).</summary>
public sealed class AiOptionsValidator : IValidateOptions<AiOptions>
{
    public ValidateOptionsResult Validate(string? name, AiOptions o)
    {
        var errors = new List<string>();
        void Range(long value, long min, long max, string key)
        {
            if (value < min || value > max)
            {
                errors.Add($"Ai:{key} must be between {min} and {max}.");
            }
        }

        void Fraction(double value, double min, double max, string key)
        {
            if (double.IsNaN(value) || value < min || value > max)
            {
                errors.Add(string.Create(CultureInfo.InvariantCulture, $"Ai:{key} must be between {min} and {max}."));
            }
        }

        Range(o.Ollama.MaximumRetries, 0, 6, "Ollama:MaximumRetries");
        Range(o.Ollama.RetryBaseDelayMilliseconds, 50, 30_000, "Ollama:RetryBaseDelayMilliseconds");
        Range(o.Embedding.Dimensions, 8, 8192, "Embedding:Dimensions");
        Range(o.Embedding.MaximumInputTokens, 64, 131_072, "Embedding:MaximumInputTokens");
        Range(o.Embedding.BatchSize, 1, 256, "Embedding:BatchSize");
        Range(o.Embedding.TimeoutSeconds, 5, 1800, "Embedding:TimeoutSeconds");
        Range(o.Generation.ContextTokens, 2048, 262_144, "Generation:ContextTokens");
        Range(o.Generation.MaximumOutputTokens, 128, 16_384, "Generation:MaximumOutputTokens");
        Range(o.Generation.TimeoutSeconds, 5, 1800, "Generation:TimeoutSeconds");
        Fraction(o.Generation.Temperature, 0, 1.5, "Generation:Temperature");
        Range(o.Indexing.PollIntervalSeconds, 1, 300, "Indexing:PollIntervalSeconds");
        Range(o.Indexing.LeaseDurationSeconds, 15, 3600, "Indexing:LeaseDurationSeconds");
        Range(o.Indexing.MaximumAttempts, 1, 20, "Indexing:MaximumAttempts");
        Range(o.Indexing.RetryDelaySeconds, 1, 3600, "Indexing:RetryDelaySeconds");
        Range(o.Indexing.MaximumConcurrentJobs, 1, 8, "Indexing:MaximumConcurrentJobs");
        Range(o.Indexing.BatchMaximumSize, 1, 5000, "Indexing:BatchMaximumSize");
        Range(o.Retrieval.SemanticCandidates, 1, 500, "Retrieval:SemanticCandidates");
        Range(o.Retrieval.LexicalCandidates, 1, 500, "Retrieval:LexicalCandidates");
        Range(o.Retrieval.IdentifierCandidates, 1, 500, "Retrieval:IdentifierCandidates");
        Range(o.Retrieval.FusionK, 1, 1000, "Retrieval:FusionK");
        Fraction(o.Retrieval.SemanticWeight, 0, 10, "Retrieval:SemanticWeight");
        Fraction(o.Retrieval.LexicalWeight, 0, 10, "Retrieval:LexicalWeight");
        Fraction(o.Retrieval.IdentifierWeight, 0, 10, "Retrieval:IdentifierWeight");
        Range(o.Retrieval.PinnedIdentifierMatches, 0, 10, "Retrieval:PinnedIdentifierMatches");
        Range(o.Retrieval.ExactSearchMaximumChunks, 0, 10_000_000, "Retrieval:ExactSearchMaximumChunks");
        Range(o.Retrieval.HnswEfSearch, 10, 1000, "Retrieval:HnswEfSearch");
        Fraction(o.Retrieval.NoiseMultiplier, 0, 1, "Retrieval:NoiseMultiplier");
        Range(o.Retrieval.MaximumEvidence, 1, 30, "Retrieval:MaximumEvidence");
        Range(o.Retrieval.ContextTokenBudget, 500, 100_000, "Retrieval:ContextTokenBudget");
        Range(o.Retrieval.NeighbourExpansionTopResults, 0, 10, "Retrieval:NeighbourExpansionTopResults");
        Fraction(o.Retrieval.AdditionalQueryWeight, 0, 2, "Retrieval:AdditionalQueryWeight");
        Fraction(o.Retrieval.FocusBoost, 1, 10, "Retrieval:FocusBoost");
        Range(o.Retrieval.MaximumUnfocusedEvidence, 0, 30, "Retrieval:MaximumUnfocusedEvidence");
        Range(o.Retrieval.MaximumSupportingEvidence, 0, 30, "Retrieval:MaximumSupportingEvidence");
        Range(o.Retrieval.MaximumCarriedEvidence, 0, 10, "Retrieval:MaximumCarriedEvidence");
        Range(o.Assistant.QueryUnderstandingMaximumOutputTokens, 128, 4096, "Assistant:QueryUnderstandingMaximumOutputTokens");
        Range(o.Assistant.QuestionMaximumLength, 20, 4000, "Assistant:QuestionMaximumLength");
        Range(o.Assistant.RequestsPerMinutePerUser, 1, 600, "Assistant:RequestsPerMinutePerUser");
        Range(o.Assistant.MaximumConcurrentGenerations, 1, 16, "Assistant:MaximumConcurrentGenerations");
        Range(o.Assistant.QueueTimeoutSeconds, 1, 600, "Assistant:QueueTimeoutSeconds");
        Range(o.Assistant.HistoryTurns, 0, 10, "Assistant:HistoryTurns");
        Range(o.Assistant.MaximumCorrectionAttempts, 0, 3, "Assistant:MaximumCorrectionAttempts");
        Range(o.Assistant.ConversationRetentionDays, 1, 3650, "Assistant:ConversationRetentionDays");
        Range(o.Assistant.MaximumConversationsPerUser, 1, 10_000, "Assistant:MaximumConversationsPerUser");

        foreach ((string key, string provider) in new[] { ("Embedding:Provider", o.Embedding.Provider), ("Generation:Provider", o.Generation.Provider) })
        {
            if (!string.Equals(provider, AiOptions.OllamaProvider, StringComparison.Ordinal) &&
                !string.Equals(provider, AiOptions.TestProvider, StringComparison.Ordinal))
            {
                errors.Add($"Ai:{key} must be '{AiOptions.OllamaProvider}' or '{AiOptions.TestProvider}'.");
            }
            else if (provider == AiOptions.TestProvider && !o.AllowTestProviders)
            {
                errors.Add($"Ai:{key} is the test provider, which is only allowed for automated tests (Ai:AllowTestProviders).");
            }
        }

        foreach ((string key, string model) in new[] { ("Embedding:Model", o.Embedding.Model), ("Generation:Model", o.Generation.Model) })
        {
            if (string.IsNullOrWhiteSpace(model) || model.Length > 80 || model.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            {
                errors.Add($"Ai:{key} must be a model name without spaces (at most 80 characters).");
            }
            else if (IsCloudModel(model))
            {
                errors.Add($"Ai:{key} names a cloud-hosted model; only local models are allowed.");
            }
        }

        if (!Uri.TryCreate(o.Ollama.BaseUrl, UriKind.Absolute, out Uri? endpoint) ||
            endpoint.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(endpoint.UserInfo) || endpoint.Query.Length > 0)
        {
            errors.Add("Ai:Ollama:BaseUrl must be an absolute http(s) URL without credentials or query.");
        }
        else if (!o.Ollama.AllowNonLoopbackEndpoint && !IsLoopback(endpoint))
        {
            errors.Add("Ai:Ollama:BaseUrl must be a loopback address (127.0.0.1, ::1 or localhost) unless Ai:Ollama:AllowNonLoopbackEndpoint is true.");
        }

        if (o.Generation.MaximumOutputTokens + o.Retrieval.ContextTokenBudget + 1500 > o.Generation.ContextTokens)
        {
            errors.Add("Ai:Generation:ContextTokens must leave room for Retrieval:ContextTokenBudget, Generation:MaximumOutputTokens and the instructions (about 1,500 tokens).");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    /// <summary>Ollama cloud models carry a "cloud" tag (e.g. "gpt-oss:120b-cloud", "model:cloud").</summary>
    public static bool IsCloudModel(string model)
    {
        int colon = model.LastIndexOf(':');
        string tag = colon < 0 ? string.Empty : model[(colon + 1)..];
        return tag.Equals("cloud", StringComparison.OrdinalIgnoreCase) || tag.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsLoopback(Uri uri) =>
        uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);
}
