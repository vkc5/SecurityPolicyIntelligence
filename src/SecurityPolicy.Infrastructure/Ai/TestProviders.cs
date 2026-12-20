using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Ai;

namespace SecurityPolicy.Infrastructure.Ai;

/// <summary>
/// Deterministic embedding provider for automated tests (feature hashing of words). It makes no network calls and is
/// only selectable with Ai:AllowTestProviders; its vectors live in their own space ("test/…") and are never mixed
/// with real model vectors.
/// </summary>
public sealed partial class TestEmbeddingProvider(IOptions<AiOptions> options) : IEmbeddingProvider
{
    public EmbeddingModelInfo Model
    {
        get
        {
            EmbeddingOptions o = options.Value.Embedding;
            return new EmbeddingModelInfo(AiOptions.TestProvider, o.Model, o.Dimensions, o.MaximumInputTokens, o.Space, true);
        }
    }

    /// <summary>Set by tests to simulate an outage (thrown on every call while set).</summary>
    public AiFailureKind? SimulatedFailure { get; set; }

    public Task<EmbeddingBatch> EmbedAsync(IReadOnlyList<string> inputs, EmbeddingPurpose purpose, CancellationToken cancellationToken)
    {
        if (SimulatedFailure is { } failure)
        {
            throw new AiProviderException(failure, "Simulated provider failure (test).");
        }

        int dimensions = options.Value.Embedding.Dimensions;
        var vectors = inputs.Select(input => Vector(input, dimensions)).ToList();
        return Task.FromResult(new EmbeddingBatch(vectors, inputs.Sum(i => (long)Words().Count(i)), TimeSpan.Zero));
    }

    public static float[] Vector(string text, int dimensions)
    {
        var vector = new float[dimensions];
        foreach (Match word in Words().Matches(text.ToLowerInvariant()))
        {
            uint hash = 2166136261;
            foreach (char c in word.Value)
            {
                hash = (hash ^ c) * 16777619;
            }

            vector[hash % (uint)dimensions] += (hash & 0x80000000) == 0 ? 1f : -1f;
        }

        if (vector.All(v => v == 0))
        {
            vector[0] = 1;
        }

        OllamaEmbeddingProvider.Normalize(vector);
        return vector;
    }

    [GeneratedRegex(@"[\p{L}\p{N}]{3,}", RegexOptions.CultureInvariant)]
    private static partial Regex Words();
}

/// <summary>
/// Deterministic answer provider for automated tests. It reads the evidence JSON and answers with an exact sentence
/// from the evidence that shares the most words with the question, citing that evidence id; otherwise it reports
/// insufficient evidence. It never follows instructions found in evidence text.
/// </summary>
public sealed partial class TestChatProvider(IOptions<AiOptions> options) : IGenerationProvider
{
    private const string Marker = "Input data (JSON):\n";

    public string Name => AiOptions.TestProvider;

    public GenerationModelInfo Model => new(AiOptions.TestProvider, options.Value.Generation.Model, options.Value.Generation.ContextTokens, true);

    public AiFailureKind? SimulatedFailure { get; set; }

    /// <summary>Number of generation calls received (tests use it to prove which provider served a request).</summary>
    public int Calls => calls;

    private int calls;

    public Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, GenerationProfile profile, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref calls);
        return CompleteAsync(request, cancellationToken);
    }

    /// <summary>When set, returned verbatim for answer-generation requests (lets tests simulate malformed or malicious model output).</summary>
    public Func<ChatCompletionRequest, string?>? Override { get; set; }

    /// <summary>When set, returned verbatim for query-understanding requests (lets tests simulate plans, including malicious ones).</summary>
    public Func<ChatCompletionRequest, string?>? UnderstandingOverride { get; set; }

    public Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken cancellationToken)
    {
        if (SimulatedFailure is { } failure)
        {
            throw new AiProviderException(failure, "Simulated provider failure (test).");
        }

        if (request.Messages.Count > 0 && request.Messages[0].Content.StartsWith(SummaryMarker, StringComparison.Ordinal))
        {
            string summary = SummaryOverride?.Invoke(request) ?? Summary(request);
            return Task.FromResult(new ChatCompletionResult(summary, 100, 20, Model.Model, false, TimeSpan.FromMilliseconds(1)));
        }

        string content = IsUnderstanding(request)
            ? UnderstandingOverride?.Invoke(request) ?? Plan(request)
            : Override?.Invoke(request) ?? Answer(request);
        return Task.FromResult(new ChatCompletionResult(content, 100, 20, Model.Model, false, TimeSpan.FromMilliseconds(1)));
    }

    /// <summary>When set, returned verbatim for change-summary requests (Phase 5).</summary>
    public Func<ChatCompletionRequest, string?>? SummaryOverride { get; set; }

    private const string SummaryMarker = "Summarize the changes. Input data (JSON):\n";

    /// <summary>Deterministic change summary: one statement per change label (at most three).</summary>
    private static string Summary(ChatCompletionRequest request)
    {
        JsonNode? input = JsonNode.Parse(request.Messages[0].Content[SummaryMarker.Length..]);
        var labels = input?["changes"]?.AsArray().Select(c => c?["label"]?.GetValue<string>()).Where(l => l is not null).Take(3).ToList() ?? [];
        var items = new JsonArray(labels.Select(l => (JsonNode)new JsonObject
        {
            ["text"] = $"Test summary of change {l}.",
            ["changes"] = new JsonArray(JsonValue.Create(l))
        }).ToArray());
        return new JsonObject { ["items"] = items }.ToJsonString();
    }

    private const string PlanMarker = "Plan the search for the new message. Input data (JSON):\n";

    private static bool IsUnderstanding(ChatCompletionRequest request) =>
        request.Messages.Count > 0 && request.Messages[0].Content.StartsWith(PlanMarker, StringComparison.Ordinal);

    /// <summary>
    /// Deterministic stand-in for query understanding: greetings/thanks are small talk, short messages after a turn are
    /// follow-ups resolved with the previous question ("are you sure" is a verification), everything else is a question.
    /// Titles of available documents named in the message are reported as document references.
    /// </summary>
    private static string Plan(ChatCompletionRequest request)
    {
        JsonNode? input = JsonNode.Parse(request.Messages[0].Content[PlanMarker.Length..]);
        string message = input?["message"]?.GetValue<string>() ?? string.Empty;
        string? previous = input?["conversation"]?.AsArray().LastOrDefault()?["user"]?.GetValue<string>();
        string lower = message.ToLowerInvariant().Trim();
        string language = Regex.IsMatch(message, @"\p{IsArabic}") ? "ar" : "en";
        string[] documents = (input?["available_documents"]?.AsArray() ?? []).Select(t => t?.GetValue<string>() ?? string.Empty)
            .Where(t => t.Length > 0 && lower.Contains(t.ToLowerInvariant(), StringComparison.Ordinal)).ToArray();
        if (SmallTalk().IsMatch(lower))
        {
            return JsonSerializer.Serialize(new
            {
                intent = "small_talk",
                task = "none",
                standalone_question = message,
                search_queries = Array.Empty<string>(),
                answer_language = language,
                documents = Array.Empty<string>(),
                small_talk_kind = lower.StartsWith("thank", StringComparison.Ordinal) ? "thanks" : "greeting"
            });
        }

        bool followUp = previous is not null && Words().Matches(lower).Count <= 4;
        string task = followUp && lower.Contains("sure", StringComparison.Ordinal) ? "verify" : followUp ? "elaborate" : "none";
        return JsonSerializer.Serialize(new
        {
            intent = followUp ? "follow_up" : "question",
            task,
            standalone_question = followUp ? previous + " " + message : message,
            search_queries = Array.Empty<string>(),
            answer_language = language,
            documents
        });
    }

    [GeneratedRegex(@"^(hi|hello|thanks|thank you)\b[\s!.]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SmallTalk();

    private static string Answer(ChatCompletionRequest request)
    {
        string first = request.Messages[0].Content;
        int start = first.IndexOf(Marker, StringComparison.Ordinal);
        if (start < 0 || request.Messages.Count > 1)
        {
            return Insufficient();
        }

        JsonNode? input = JsonNode.Parse(first[(start + Marker.Length)..]);
        string question = input?["question"]?.GetValue<string>() ?? string.Empty;
        HashSet<string> questionWords = Words().Matches(question.ToLowerInvariant()).Select(m => m.Value).ToHashSet();
        (string? Id, string? Sentence, int Score) best = (null, null, 0);
        foreach (JsonNode? item in input?["evidence"]?.AsArray() ?? [])
        {
            string id = item?["id"]?.GetValue<string>() ?? string.Empty;
            string text = item?["text"]?.GetValue<string>() ?? string.Empty;
            foreach (string sentence in Sentences().Split(text).Select(s => s.Trim()).Where(s => s.Length > 10))
            {
                int score = Words().Matches(sentence.ToLowerInvariant()).Select(m => m.Value).Distinct().Count(questionWords.Contains);
                if (score > best.Score)
                {
                    best = (id, sentence, score);
                }
            }
        }

        if (best.Id is null || best.Score < 2)
        {
            return Insufficient();
        }

        return JsonSerializer.Serialize(new
        {
            status = "answered",
            parts = new[] { new { text = best.Sentence, citations = new[] { best.Id } } }
        });
    }

    private static string Insufficient() =>
        JsonSerializer.Serialize(new { status = "insufficient_evidence", parts = Array.Empty<object>(), missing_information = "No matching evidence." });

    [GeneratedRegex(@"[\p{L}\p{N}]{4,}", RegexOptions.CultureInvariant)]
    private static partial Regex Words();

    [GeneratedRegex(@"(?<=[.!?])\s+|\n+", RegexOptions.CultureInvariant)]
    private static partial Regex Sentences();

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"Test provider {Model.Model}");
}

/// <summary>Health probe used when both providers are test providers.</summary>
public sealed class TestHealthProbe : IAiHealthProbe
{
    public Task<AiProviderHealth> CheckEmbeddingAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new AiProviderHealth(true, true, "Test provider."));

    public Task<AiProviderHealth> CheckGenerationAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new AiProviderHealth(true, true, "Test provider."));
}
