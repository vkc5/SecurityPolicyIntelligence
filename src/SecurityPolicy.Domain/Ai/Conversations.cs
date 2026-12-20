namespace SecurityPolicy.Domain.Ai;

public enum ConversationRole
{
    User = 0,
    Assistant = 1
}

/// <summary>Outcome of one assistant turn. Stable names (stored and shown).</summary>
public enum AnswerStatus
{
    Answered = 0,
    InsufficientEvidence = 1,
    ClarificationNeeded = 2,
    Conflict = 3,
    /// <summary>The AI service was unavailable or returned an unusable response; no answer was produced.</summary>
    Unavailable = 4,
    /// <summary>The question was rejected before retrieval (validation or limits).</summary>
    Rejected = 5,
    /// <summary>A conversational reply (greeting, thanks, help, out-of-scope request): no documents were used or cited.</summary>
    Conversational = 6
}

public enum AnswerFeedback
{
    None = 0,
    Helpful = 1,
    NotHelpful = 2
}

/// <summary>An employee's private assistant conversation. Only the owner can read, rename or delete it.</summary>
public sealed class Conversation
{
    public const int TitleMaxLength = 120;

    private Conversation() { }

    public Conversation(Guid ownerUserId, string title, DateTimeOffset now)
    {
        Id = Guid.NewGuid();
        OwnerUserId = ownerUserId;
        CreatedAtUtc = now;
        LastActivityAtUtc = now;
        Rename(title, now);
    }

    public Guid Id { get; private set; }
    public Guid OwnerUserId { get; private set; }
    public string Title { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset LastActivityAtUtc { get; private set; }
    public int MessageCount { get; private set; }

    public void Rename(string title, DateTimeOffset now)
    {
        string clean = new string((title ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (clean.Length == 0)
        {
            throw new ArgumentException("A title is required.", nameof(title));
        }

        Title = clean.Length <= TitleMaxLength ? clean : clean[..TitleMaxLength].TrimEnd();
        LastActivityAtUtc = now;
    }

    public void Touch(int addedMessages, DateTimeOffset now)
    {
        MessageCount += addedMessages;
        LastActivityAtUtc = now;
    }
}

/// <summary>
/// One turn. User turns hold the question; assistant turns hold the validated answer (plain text with citation labels
/// such as [S1]) and its structured parts, plus metrics without any document text in logs. Citations live in
/// <see cref="MessageCitation"/> and are re-authorized every time the message is shown.
/// </summary>
public sealed class ConversationMessage
{
    public const int QuestionMaxLength = 2000;
    public const int ModelMaxLength = 120;
    public const int ProviderMaxLength = 40;

    private ConversationMessage() { }

    public static ConversationMessage Question(Guid conversationId, int sequence, string text, DateTimeOffset now) =>
        new()
        {
            Id = Guid.NewGuid(),
            ConversationId = conversationId,
            Sequence = sequence,
            Role = ConversationRole.User,
            Content = text,
            CreatedAtUtc = now
        };

    public static ConversationMessage Answer(Guid conversationId, int sequence, AnswerStatus status, string content, string? partsJson,
        AnswerMetrics metrics, DateTimeOffset now) =>
        new()
        {
            Id = Guid.NewGuid(),
            ConversationId = conversationId,
            Sequence = sequence,
            Role = ConversationRole.Assistant,
            Status = status,
            Content = content,
            PartsJson = partsJson,
            GenerationModel = Truncate(metrics.GenerationModel, ModelMaxLength),
            GenerationProvider = Truncate(metrics.GenerationProvider, ProviderMaxLength),
            GenerationFallback = metrics.GenerationFallback,
            EmbeddingSpace = Truncate(metrics.EmbeddingSpace, EmbeddingJob.SpaceMaxLength),
            RetrievalMilliseconds = metrics.RetrievalMilliseconds,
            GenerationMilliseconds = metrics.GenerationMilliseconds,
            PromptTokens = metrics.PromptTokens,
            CompletionTokens = metrics.CompletionTokens,
            ValidationAttempts = metrics.ValidationAttempts,
            CreatedAtUtc = now
        };

    public Guid Id { get; private set; }
    public Guid ConversationId { get; private set; }
    public int Sequence { get; private set; }
    public ConversationRole Role { get; private set; }
    public AnswerStatus? Status { get; private set; }
    public string Content { get; private set; } = string.Empty;

    /// <summary>Validated answer parts as JSON: [{ "text": "...", "citations": ["S1"] }]. Null for questions.</summary>
    public string? PartsJson { get; private set; }

    public string? GenerationModel { get; private set; }

    /// <summary>Provider that actually generated the answer (Ollama, DeepSeek, Test). Null for answers stored before the hybrid AI enhancement (all local).</summary>
    public string? GenerationProvider { get; private set; }

    /// <summary>Generated locally because the external provider failed and the administrator had enabled fallback.</summary>
    public bool GenerationFallback { get; private set; }

    public string? EmbeddingSpace { get; private set; }
    public int? RetrievalMilliseconds { get; private set; }
    public int? GenerationMilliseconds { get; private set; }
    public int? PromptTokens { get; private set; }
    public int? CompletionTokens { get; private set; }
    public int? ValidationAttempts { get; private set; }
    public AnswerFeedback Feedback { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }

    public const string RemovedForDeletedSourceText = "This answer was removed because a document it relied on was permanently deleted.";

    /// <summary>Removes an answer derived from a permanently deleted document (its text and structure are discarded).</summary>
    public void RemoveForDeletedSource()
    {
        Content = RemovedForDeletedSourceText;
        PartsJson = null;
    }

    public void SetFeedback(AnswerFeedback feedback)
    {
        if (Role != ConversationRole.Assistant)
        {
            throw new InvalidOperationException("Only answers can receive feedback.");
        }

        Feedback = feedback;
    }

    private static string? Truncate(string? value, int max) => value is null ? null : value.Length <= max ? value : value[..max];
}

public sealed record AnswerMetrics(string? GenerationModel, string? EmbeddingSpace, int? RetrievalMilliseconds,
    int? GenerationMilliseconds, int? PromptTokens, int? CompletionTokens, int? ValidationAttempts, string? GenerationProvider = null,
    bool GenerationFallback = false);

/// <summary>
/// A validated reference from an answer to the exact stored chunk text it relies on. Stores locations only — never
/// document titles or text — so a later permission change hides the source instead of leaking a stored copy.
/// </summary>
public sealed class MessageCitation
{
    public const int LabelMaxLength = 8;

    private MessageCitation() { }

    public MessageCitation(Guid messageId, string label, int ordinal, Guid chunkId, Guid documentId, Guid documentVersionId, Guid resultId,
        int generation, int startOffset, int endOffset, string contentHash, bool supportVerified)
    {
        Id = Guid.NewGuid();
        MessageId = messageId;
        Label = label;
        Ordinal = ordinal;
        ChunkId = chunkId;
        DocumentId = documentId;
        DocumentVersionId = documentVersionId;
        ResultId = resultId;
        Generation = generation;
        StartOffset = startOffset;
        EndOffset = endOffset;
        ContentHash = contentHash;
        SupportVerified = supportVerified;
    }

    public Guid Id { get; private set; }
    public Guid MessageId { get; private set; }
    public string Label { get; private set; } = string.Empty;
    public int Ordinal { get; private set; }
    public Guid ChunkId { get; private set; }
    public Guid DocumentId { get; private set; }
    public Guid DocumentVersionId { get; private set; }
    public Guid ResultId { get; private set; }
    public int Generation { get; private set; }

    /// <summary>Offsets (normalized text of the result) of the cited span: the chunk's own content, excluding overlap.</summary>
    public int StartOffset { get; private set; }

    public int EndOffset { get; private set; }

    /// <summary>The chunk's content hash at answer time; a mismatch later means the cited text changed.</summary>
    public string ContentHash { get; private set; } = string.Empty;

    /// <summary>Whether the deterministic claim-support check passed for at least one claim citing this source.</summary>
    public bool SupportVerified { get; private set; }
}
