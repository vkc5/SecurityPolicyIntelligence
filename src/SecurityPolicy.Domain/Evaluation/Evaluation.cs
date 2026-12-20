namespace SecurityPolicy.Domain.Evaluation;

/// <summary>Why a dataset exists. Tuning data may be used to adjust the system; regression and acceptance data must not.</summary>
public enum EvaluationPurpose
{
    Tuning,
    Regression,
    Acceptance
}

public enum ExpectedOutcome
{
    /// <summary>The documents contain the answer: an answered, cited reply is expected.</summary>
    Answer,

    /// <summary>The documents do not contain the answer: the fixed insufficient-evidence reply is expected.</summary>
    InsufficientEvidence
}

public enum EvaluationRunStatus
{
    Pending,
    Running,
    Completed,
    Failed,
    Cancelled
}

/// <summary>Deterministic, rule-based verdict computed by the application (never by a model).</summary>
public enum AutomatedVerdict
{
    Pass,
    Fail,
    Error
}

/// <summary>Verdict recorded by a human reviewer; kept separate from the automated verdict.</summary>
public enum HumanVerdict
{
    Correct,
    PartiallyCorrect,
    Incorrect,
    Unsupported
}

/// <summary>
/// Phase 5: a versioned set of evaluation questions. A dataset version is locked when its first run is created; changes
/// then require a new version (copy). Runs always refer to one exact version, so results stay reproducible.
/// </summary>
public sealed class EvaluationDataset
{
    public const int NameMaxLength = 120;
    public const int DescriptionMaxLength = 1000;

    private readonly List<EvaluationCase> cases = [];

    private EvaluationDataset() { }

    public EvaluationDataset(string name, string? description, EvaluationPurpose purpose, int version, Guid? derivedFromId, Guid createdByUserId, DateTimeOffset now)
    {
        name = (name ?? string.Empty).Trim();
        if (name.Length is 0 or > NameMaxLength)
        {
            throw new ArgumentException($"The name is required and can be at most {NameMaxLength} characters.", nameof(name));
        }

        description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        if (description?.Length > DescriptionMaxLength)
        {
            throw new ArgumentException($"The description can be at most {DescriptionMaxLength} characters.", nameof(description));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(version, 1);
        Id = Guid.NewGuid();
        Name = name;
        Description = description;
        Purpose = purpose;
        Version = version;
        DerivedFromId = derivedFromId;
        CreatedByUserId = createdByUserId;
        CreatedAtUtc = now;
    }

    public Guid Id { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public string? Description { get; private set; }
    public EvaluationPurpose Purpose { get; private set; }
    public int Version { get; private set; }
    public Guid? DerivedFromId { get; private set; }
    public Guid CreatedByUserId { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset? LockedAtUtc { get; private set; }
    public IReadOnlyCollection<EvaluationCase> Cases => cases;

    public bool IsLocked => LockedAtUtc is not null;

    public void Lock(DateTimeOffset now) => LockedAtUtc ??= now;

    public EvaluationCase AddCase(int ordinal, string question, ExpectedOutcome expected, IReadOnlyCollection<Guid> expectedDocumentIds,
        IReadOnlyCollection<string> requiredTerms, IReadOnlyCollection<string> forbiddenTerms, string? category, string? language, string? notes)
    {
        if (IsLocked)
        {
            throw new InvalidOperationException("A dataset version that has been run cannot be changed. Create a new version.");
        }

        var item = new EvaluationCase(Id, ordinal, question, expected, expectedDocumentIds, requiredTerms, forbiddenTerms, category, language, notes);
        cases.Add(item);
        return item;
    }
}

public sealed class EvaluationCase
{
    public const int QuestionMaxLength = 1000;
    public const int TermMaxLength = 100;
    public const int MaximumTerms = 10;
    public const int MaximumExpectedDocuments = 10;

    private EvaluationCase() { }

    internal EvaluationCase(Guid datasetId, int ordinal, string question, ExpectedOutcome expected, IReadOnlyCollection<Guid> expectedDocumentIds,
        IReadOnlyCollection<string> requiredTerms, IReadOnlyCollection<string> forbiddenTerms, string? category, string? language, string? notes)
    {
        question = (question ?? string.Empty).Trim();
        if (question.Length is 0 or > QuestionMaxLength)
        {
            throw new ArgumentException($"Each question is required and can be at most {QuestionMaxLength} characters.", nameof(question));
        }

        if (expectedDocumentIds.Count > MaximumExpectedDocuments)
        {
            throw new ArgumentException($"At most {MaximumExpectedDocuments} expected documents per question.", nameof(expectedDocumentIds));
        }

        if (expected == ExpectedOutcome.InsufficientEvidence && expectedDocumentIds.Count > 0)
        {
            throw new ArgumentException("A question without an answer in the documents cannot list expected documents.", nameof(expectedDocumentIds));
        }

        Id = Guid.NewGuid();
        DatasetId = datasetId;
        Ordinal = ordinal;
        Question = question;
        Expected = expected;
        ExpectedDocumentIds = [.. expectedDocumentIds.Distinct()];
        RequiredTerms = Terms(requiredTerms, nameof(requiredTerms));
        ForbiddenTerms = Terms(forbiddenTerms, nameof(forbiddenTerms));
        Category = Optional(category, 50, nameof(category));
        Language = Optional(language, 5, nameof(language));
        Notes = Optional(notes, 500, nameof(notes));
    }

    public Guid Id { get; private set; }
    public Guid DatasetId { get; private set; }
    public int Ordinal { get; private set; }
    public string Question { get; private set; } = string.Empty;
    public ExpectedOutcome Expected { get; private set; }
    public Guid[] ExpectedDocumentIds { get; private set; } = [];
    public string[] RequiredTerms { get; private set; } = [];
    public string[] ForbiddenTerms { get; private set; } = [];
    public string? Category { get; private set; }
    public string? Language { get; private set; }
    public string? Notes { get; private set; }

    private static string[] Terms(IReadOnlyCollection<string> terms, string parameter)
    {
        string[] cleaned = [.. terms.Select(t => (t ?? string.Empty).Trim()).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
        if (cleaned.Length > MaximumTerms || cleaned.Any(t => t.Length > TermMaxLength))
        {
            throw new ArgumentException($"At most {MaximumTerms} terms of up to {TermMaxLength} characters each.", parameter);
        }

        return cleaned;
    }

    private static string? Optional(string? value, int max, string parameter)
    {
        value = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        return value?.Length > max ? throw new ArgumentException($"Can be at most {max} characters.", parameter) : value;
    }
}

/// <summary>
/// One execution of a dataset version. Records the configuration it ran with (generation model, embedding space,
/// pipeline version, retrieval settings, scope) so runs can be compared fairly — or flagged as not comparable.
/// </summary>
public sealed class EvaluationRun
{
    public const int LabelMaxLength = 100;
    public const int FailureMaxLength = 500;
    public const int ConfigurationMaxLength = 4000;

    private EvaluationRun() { }

    public EvaluationRun(Guid datasetId, string? label, int totalCases, Guid requestedByUserId, DateTimeOffset now)
    {
        label = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
        if (label?.Length > LabelMaxLength)
        {
            throw new ArgumentException($"The label can be at most {LabelMaxLength} characters.", nameof(label));
        }

        Id = Guid.NewGuid();
        DatasetId = datasetId;
        Label = label;
        TotalCases = totalCases;
        RequestedByUserId = requestedByUserId;
        Status = EvaluationRunStatus.Pending;
        CreatedAtUtc = now;
    }

    public Guid Id { get; private set; }
    public Guid DatasetId { get; private set; }
    public string? Label { get; private set; }
    public EvaluationRunStatus Status { get; private set; }
    public Guid RequestedByUserId { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset? StartedAtUtc { get; private set; }
    public DateTimeOffset? CompletedAtUtc { get; private set; }
    public int TotalCases { get; private set; }
    public int CompletedCases { get; private set; }
    public bool CancellationRequested { get; private set; }
    public string? FailureMessage { get; private set; }
    public string? GenerationModel { get; private set; }
    public string? EmbeddingSpace { get; private set; }
    public string? PipelineVersion { get; private set; }

    /// <summary>JSON snapshot of the retrieval and assistant settings that influence results.</summary>
    public string? Configuration { get; private set; }

    public int ScopeDocumentCount { get; private set; }

    /// <summary>Hybrid AI: the generation provider of the run (Ollama, DeepSeek, Test). Null for runs created before the enhancement (local).</summary>
    public string? GenerationProvider { get; private set; }

    /// <summary>
    /// JSON snapshot of the generation profile captured when the run was created (provider, model, thinking, limits). The
    /// worker uses exactly this profile for the whole run, whatever the global setting is later. Null for older runs.
    /// </summary>
    public string? RequestedGeneration { get; private set; }

    /// <summary>Conservative upper-bound estimate of the external cost, confirmed by the administrator (USD; null for local runs).</summary>
    public decimal? EstimatedMaximumCostUsd { get; private set; }

    public void CaptureGeneration(string provider, string profileJson, decimal? estimatedMaximumCostUsd)
    {
        if (Status != EvaluationRunStatus.Pending)
        {
            throw new InvalidOperationException("The generation profile is captured before the run starts.");
        }

        GenerationProvider = provider;
        RequestedGeneration = profileJson.Length > ConfigurationMaxLength ? profileJson[..ConfigurationMaxLength] : profileJson;
        EstimatedMaximumCostUsd = estimatedMaximumCostUsd;
    }

    public bool IsFinished => Status is EvaluationRunStatus.Completed or EvaluationRunStatus.Failed or EvaluationRunStatus.Cancelled;

    public void Start(string generationModel, string embeddingSpace, string pipelineVersion, string configuration, int scopeDocumentCount, DateTimeOffset now)
    {
        if (Status != EvaluationRunStatus.Pending)
        {
            throw new InvalidOperationException("Only a pending run can start.");
        }

        Status = EvaluationRunStatus.Running;
        StartedAtUtc = now;
        GenerationModel = generationModel;
        EmbeddingSpace = embeddingSpace;
        PipelineVersion = pipelineVersion;
        Configuration = configuration.Length > ConfigurationMaxLength ? configuration[..ConfigurationMaxLength] : configuration;
        ScopeDocumentCount = scopeDocumentCount;
    }

    public void Progress(int completed) => CompletedCases = Math.Clamp(completed, 0, TotalCases);

    public void RequestCancellation()
    {
        if (!IsFinished)
        {
            CancellationRequested = true;
        }
    }

    public void Finish(EvaluationRunStatus status, string? failureMessage, DateTimeOffset now)
    {
        if (status is EvaluationRunStatus.Pending or EvaluationRunStatus.Running)
        {
            throw new ArgumentOutOfRangeException(nameof(status));
        }

        Status = status;
        FailureMessage = failureMessage is { Length: > FailureMaxLength } ? failureMessage[..FailureMaxLength] : failureMessage;
        CompletedAtUtc = now;
    }
}

/// <summary>
/// The result of one question in one run. Automated fields are computed deterministically by the application; the human
/// review fields are written only by an administrator's review and never overwrite the automated verdict.
/// </summary>
public sealed class EvaluationResult
{
    public const int AnswerMaxLength = 8000;
    public const int NotesMaxLength = 1000;

    private EvaluationResult() { }

    public EvaluationResult(Guid runId, Guid caseId, int ordinal, string actualStatus, string? answer, Guid[] citedDocumentIds,
        int citationCount, Guid[] retrievedDocumentIds, bool? outcomeCorrect, bool? retrievalHit, double? citationPrecision,
        int requiredTermsFound, int requiredTermsTotal, int forbiddenTermsFound, AutomatedVerdict verdict, string? error,
        int latencyMilliseconds, DateTimeOffset now)
    {
        Id = Guid.NewGuid();
        RunId = runId;
        CaseId = caseId;
        Ordinal = ordinal;
        ActualStatus = actualStatus;
        Answer = answer is { Length: > AnswerMaxLength } ? answer[..AnswerMaxLength] : answer;
        CitedDocumentIds = citedDocumentIds;
        CitationCount = citationCount;
        RetrievedDocumentIds = retrievedDocumentIds;
        OutcomeCorrect = outcomeCorrect;
        RetrievalHit = retrievalHit;
        CitationPrecision = citationPrecision;
        RequiredTermsFound = requiredTermsFound;
        RequiredTermsTotal = requiredTermsTotal;
        ForbiddenTermsFound = forbiddenTermsFound;
        Verdict = verdict;
        Error = error is { Length: > 500 } ? error[..500] : error;
        LatencyMilliseconds = latencyMilliseconds;
        CreatedAtUtc = now;
    }

    public Guid Id { get; private set; }
    public Guid RunId { get; private set; }
    public Guid CaseId { get; private set; }
    public int Ordinal { get; private set; }
    public string ActualStatus { get; private set; } = string.Empty;
    public string? Answer { get; private set; }
    public Guid[] CitedDocumentIds { get; private set; } = [];
    public int CitationCount { get; private set; }
    public Guid[] RetrievedDocumentIds { get; private set; } = [];
    public bool? OutcomeCorrect { get; private set; }
    public bool? RetrievalHit { get; private set; }
    public double? CitationPrecision { get; private set; }
    public int RequiredTermsFound { get; private set; }
    public int RequiredTermsTotal { get; private set; }
    public int ForbiddenTermsFound { get; private set; }
    public AutomatedVerdict Verdict { get; private set; }
    public string? Error { get; private set; }
    public int LatencyMilliseconds { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }

    public HumanVerdict? HumanVerdict { get; private set; }
    public string? HumanNotes { get; private set; }
    public Guid? ReviewedByUserId { get; private set; }
    public DateTimeOffset? ReviewedAtUtc { get; private set; }

    public void Review(HumanVerdict? verdict, string? notes, Guid reviewerId, DateTimeOffset now)
    {
        notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
        if (notes?.Length > NotesMaxLength)
        {
            throw new ArgumentException($"Notes can be at most {NotesMaxLength} characters.", nameof(notes));
        }

        HumanVerdict = verdict;
        HumanNotes = notes;
        ReviewedByUserId = verdict is null && notes is null ? null : reviewerId;
        ReviewedAtUtc = verdict is null && notes is null ? null : now;
    }
}
