namespace SecurityPolicy.Domain.Ai;

public enum EmbeddingJobStatus
{
    Pending = 0,
    Running = 1,
    Completed = 2,
    Failed = 3,
    Cancelled = 4
}

/// <summary>Why an embedding job was created.</summary>
public enum EmbeddingJobTrigger
{
    /// <summary>A processing result was published (new upload, version or reprocessing).</summary>
    Published = 0,
    Manual = 1,
    Batch = 2,
    Reindex = 3,
    Retry = 4
}

/// <summary>Sanitized failure categories (stored and shown to administrators). Never contain provider payloads.</summary>
public enum EmbeddingFailureCode
{
    ProviderUnavailable = 0,
    ProviderRateLimited = 1,
    ProviderTimeout = 2,
    ProviderRejected = 3,
    InvalidResponse = 4,
    DimensionMismatch = 5,
    InputTooLong = 6,
    SourceUnavailable = 7,
    DatabaseFailure = 8,
    Interrupted = 9,
    UnexpectedFailure = 10,
    Disabled = 11
}

public static class EmbeddingFailures
{
    /// <summary>Transient categories that may succeed later; the others need an administrator or a configuration change.</summary>
    public static bool IsRetryable(EmbeddingFailureCode code) => code is
        EmbeddingFailureCode.ProviderUnavailable or
        EmbeddingFailureCode.ProviderRateLimited or
        EmbeddingFailureCode.ProviderTimeout or
        EmbeddingFailureCode.DatabaseFailure or
        EmbeddingFailureCode.Interrupted or
        EmbeddingFailureCode.UnexpectedFailure;
}

/// <summary>
/// Durable unit of embedding work: compute vectors for every chunk of one processing result in one embedding space
/// (provider/model/dimensions). Same lease semantics as <c>DocumentProcessingJob</c>: a worker may change the job only
/// while it holds an unexpired lease, so a stale worker cannot overwrite progress. A Completed job means the result is
/// fully indexed in that space; vectors are written in batches, so a retried job resumes where it stopped.
/// </summary>
public sealed class EmbeddingJob
{
    public const int SpaceMaxLength = 120;
    public const int FailureMessageMaxLength = 500;
    public const int WorkerIdentifierMaxLength = 100;

    private EmbeddingJob() { }

    public EmbeddingJob(Guid documentId, Guid documentVersionId, Guid resultId, int generation, string embeddingSpace,
        EmbeddingJobTrigger trigger, int maximumAttempts, int chunkCount, Guid? requestedByUserId, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(embeddingSpace);
        if (embeddingSpace.Length > SpaceMaxLength)
        {
            throw new ArgumentOutOfRangeException(nameof(embeddingSpace));
        }

        if (maximumAttempts is < 1 or > 20)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumAttempts));
        }

        Id = Guid.NewGuid();
        DocumentId = documentId;
        DocumentVersionId = documentVersionId;
        ResultId = resultId;
        Generation = generation;
        EmbeddingSpace = embeddingSpace;
        Trigger = trigger;
        MaximumAttempts = maximumAttempts;
        ChunkCount = Math.Max(0, chunkCount);
        RequestedByUserId = requestedByUserId;
        Status = EmbeddingJobStatus.Pending;
        CreatedAtUtc = now;
        AvailableAtUtc = now;
        UpdatedAtUtc = now;
    }

    public Guid Id { get; private set; }
    public Guid DocumentId { get; private set; }
    public Guid DocumentVersionId { get; private set; }
    public Guid ResultId { get; private set; }
    public int Generation { get; private set; }
    public string EmbeddingSpace { get; private set; } = string.Empty;
    public EmbeddingJobTrigger Trigger { get; private set; }
    public EmbeddingJobStatus Status { get; private set; }
    public int AttemptCount { get; private set; }
    public int MaximumAttempts { get; private set; }
    public int ChunkCount { get; private set; }

    /// <summary>Chunks that have a vector in this space (embedded now or reused from an identical input).</summary>
    public int EmbeddedCount { get; private set; }

    /// <summary>Vectors copied from an existing embedding with the same input hash instead of calling the provider.</summary>
    public int ReusedCount { get; private set; }

    /// <summary>Provider-reported input tokens for the vectors this job created (0 when the provider reports none).</summary>
    public long InputTokenCount { get; private set; }

    /// <summary>Hash of the document facts that enter the embedding context (title, category, versions); detects stale vectors.</summary>
    public string ContextFingerprint { get; private set; } = string.Empty;

    public Guid? RequestedByUserId { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset AvailableAtUtc { get; private set; }
    public DateTimeOffset? StartedAtUtc { get; private set; }
    public DateTimeOffset? CompletedAtUtc { get; private set; }
    public DateTimeOffset? LeaseExpiresAtUtc { get; private set; }
    public Guid? LeaseToken { get; private set; }
    public string? WorkerIdentifier { get; private set; }
    public EmbeddingFailureCode? FailureCode { get; private set; }
    public string? SafeFailureMessage { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public bool IsActive => Status is EmbeddingJobStatus.Pending or EmbeddingJobStatus.Running;

    public bool HoldsLease(Guid leaseToken, DateTimeOffset now) =>
        Status == EmbeddingJobStatus.Running && LeaseToken == leaseToken && LeaseExpiresAtUtc > now;

    public void RecordProgress(int embeddedCount, int reusedDelta, long tokensDelta, Guid leaseToken, DateTimeOffset now)
    {
        RequireLease(leaseToken, now);
        EmbeddedCount = Math.Clamp(embeddedCount, 0, ChunkCount);
        ReusedCount += Math.Max(0, reusedDelta);
        InputTokenCount += Math.Max(0, tokensDelta);
        UpdatedAtUtc = now;
    }

    public void Complete(int embeddedCount, string contextFingerprint, Guid leaseToken, DateTimeOffset now)
    {
        RequireLease(leaseToken, now);
        Require(embeddedCount == ChunkCount, "A job completes only when every chunk has a vector.");
        EmbeddedCount = embeddedCount;
        ContextFingerprint = contextFingerprint;
        Status = EmbeddingJobStatus.Completed;
        FailureCode = null;
        SafeFailureMessage = null;
        Finish(now);
    }

    /// <summary>Running → Pending (retryable, attempts left) or Running → Failed.</summary>
    public void Fail(EmbeddingFailureCode code, string safeMessage, DateTimeOffset retryAtUtc, Guid leaseToken, DateTimeOffset now)
    {
        RequireLease(leaseToken, now);
        FailureCode = code;
        SafeFailureMessage = Truncate(safeMessage, FailureMessageMaxLength);
        if (EmbeddingFailures.IsRetryable(code) && AttemptCount < MaximumAttempts)
        {
            ReturnToQueue(retryAtUtc, now);
            return;
        }

        Status = EmbeddingJobStatus.Failed;
        Finish(now);
    }

    /// <summary>Pending → Cancelled, or Running → Cancelled (the worker sees the change at its next lease check).</summary>
    public void Cancel(DateTimeOffset now)
    {
        Require(IsActive, "Only pending or running jobs can be cancelled.");
        Status = EmbeddingJobStatus.Cancelled;
        FailureCode = null;
        SafeFailureMessage = "Cancelled by an administrator.";
        Finish(now);
    }

    private void ReturnToQueue(DateTimeOffset availableAtUtc, DateTimeOffset now)
    {
        Status = EmbeddingJobStatus.Pending;
        AvailableAtUtc = availableAtUtc < now ? now : availableAtUtc;
        LeaseToken = null;
        LeaseExpiresAtUtc = null;
        WorkerIdentifier = null;
        UpdatedAtUtc = now;
    }

    private void Finish(DateTimeOffset now)
    {
        CompletedAtUtc = now;
        LeaseToken = null;
        LeaseExpiresAtUtc = null;
        UpdatedAtUtc = now;
    }

    private void RequireLease(Guid leaseToken, DateTimeOffset now) =>
        Require(HoldsLease(leaseToken, now), "The embedding lease is not held (expired, cancelled or claimed by another worker).");

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static string? Truncate(string? value, int max) => value is null ? null : value.Length <= max ? value : value[..max];
}

/// <summary>
/// The vector of one chunk in one embedding space. Immutable: when the chunk text or its context changes, a new
/// generation (new chunk rows) or a re-index writes new rows; vectors from different spaces are never compared.
/// The chunk text is not duplicated here — only hashes that prove which input produced the vector.
/// </summary>
public sealed class ChunkEmbedding
{
    private ChunkEmbedding() { }

    public ChunkEmbedding(Guid chunkId, Guid resultId, Guid documentId, Guid documentVersionId, int generation, string embeddingSpace,
        float[] vector, string contentHash, string contextHash, string inputHash, int? inputTokenCount, Guid jobId, DateTimeOffset now)
    {
        if (vector.Length == 0 || vector.Any(v => !float.IsFinite(v)))
        {
            throw new ArgumentException("A finite, non-empty vector is required.", nameof(vector));
        }

        Id = Guid.NewGuid();
        ChunkId = chunkId;
        ResultId = resultId;
        DocumentId = documentId;
        DocumentVersionId = documentVersionId;
        Generation = generation;
        EmbeddingSpace = embeddingSpace;
        Dimensions = vector.Length;
        Vector = vector;
        ContentHash = contentHash;
        ContextHash = contextHash;
        InputHash = inputHash;
        InputTokenCount = inputTokenCount;
        JobId = jobId;
        CreatedAtUtc = now;
    }

    public Guid Id { get; private set; }
    public Guid ChunkId { get; private set; }
    public Guid ResultId { get; private set; }
    public Guid DocumentId { get; private set; }
    public Guid DocumentVersionId { get; private set; }
    public int Generation { get; private set; }
    public string EmbeddingSpace { get; private set; } = string.Empty;
    public int Dimensions { get; private set; }
    public float[] Vector { get; private set; } = [];

    /// <summary>The chunk's own <c>ContentHash</c> at embedding time (source text).</summary>
    public string ContentHash { get; private set; } = string.Empty;

    /// <summary>SHA-256 of the context header (document title, category, versions, sections).</summary>
    public string ContextHash { get; private set; } = string.Empty;

    /// <summary>SHA-256 of the complete embedding input (header + chunk text).</summary>
    public string InputHash { get; private set; } = string.Empty;

    /// <summary>Provider-reported token count of the input, when the provider reports it.</summary>
    public int? InputTokenCount { get; private set; }

    public Guid JobId { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
}
