using System.ComponentModel.DataAnnotations;

namespace SecurityPolicy.Contracts.Evaluation;

public sealed record EvaluationDatasetSummaryResponse(
    Guid Id,
    string Name,
    int Version,
    string Purpose,
    string? Description,
    int CaseCount,
    bool Locked,
    int RunCount,
    DateTimeOffset CreatedAtUtc,
    string CreatedByName);

public sealed record ExpectedDocumentResponse(Guid Id, string Title, bool Active);

public sealed record EvaluationCaseResponse(
    Guid Id,
    int Ordinal,
    string Question,
    string Expected,
    IReadOnlyList<ExpectedDocumentResponse> ExpectedDocuments,
    IReadOnlyList<string> RequiredTerms,
    IReadOnlyList<string> ForbiddenTerms,
    string? Category,
    string? Language,
    string? Notes);

public sealed record EvaluationDatasetResponse(EvaluationDatasetSummaryResponse Summary, IReadOnlyList<EvaluationCaseResponse> Cases);

/// <param name="Expected">Answer or InsufficientEvidence.</param>
/// <param name="ExpectedDocuments">Documents that contain the answer: document id, publication identifier or exact title.</param>
public sealed record EvaluationCaseInput(
    [Required, StringLength(1000)] string Question,
    [Required, StringLength(30)] string Expected,
    [MaxLength(10)] IReadOnlyList<string>? ExpectedDocuments,
    [MaxLength(10)] IReadOnlyList<string>? RequiredTerms,
    [MaxLength(10)] IReadOnlyList<string>? ForbiddenTerms,
    [StringLength(50)] string? Category,
    [StringLength(5)] string? Language,
    [StringLength(500)] string? Notes);

/// <param name="Purpose">Tuning, Regression or Acceptance.</param>
/// <param name="DerivedFromId">Creates the next version of an existing dataset (same name and purpose).</param>
public sealed record CreateEvaluationDatasetRequest(
    [Required, StringLength(120)] string Name,
    [Required, StringLength(20)] string Purpose,
    [StringLength(1000)] string? Description,
    [Required, MinLength(1), MaxLength(500)] IReadOnlyList<EvaluationCaseInput> Cases,
    Guid? DerivedFromId = null);

/// <param name="GenerationProvider">Hybrid AI: "Active" (default, the provider active when the run is created), "Ollama" or "DeepSeek".</param>
/// <param name="ThinkingEnabled">DeepSeek only: overrides the thinking setting for this run (null keeps the administrator setting).</param>
/// <param name="ConfirmEstimatedCost">Required for runs that use the external (paid) provider: the administrator confirmed the estimate.</param>
public sealed record StartEvaluationRunRequest([Required] Guid DatasetId, [StringLength(100)] string? Label, string? GenerationProvider = null,
    bool? ThinkingEnabled = null, bool ConfirmEstimatedCost = false);

/// <param name="Numerator">Null when the metric is an average rather than a ratio.</param>
/// <param name="Value">Null when the denominator is zero (not applicable) — never shown as 0%.</param>
/// <param name="Source">Automated (deterministic rules) or Human (reviewer verdicts). No model-assisted grading exists.</param>
public sealed record EvaluationMetricResponse(string Name, string Definition, double? Numerator, int Denominator, double? Value, string Source, string Unit);

public sealed record EvaluationMetricsResponse(
    IReadOnlyList<EvaluationMetricResponse> Metrics,
    int Results,
    int Reviewed,
    int? LatencyMedianMs,
    int? LatencyP95Ms);

public sealed record EvaluationRunResponse(
    Guid Id,
    Guid DatasetId,
    string DatasetName,
    int DatasetVersion,
    string Purpose,
    string? Label,
    string Status,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    int TotalCases,
    int CompletedCases,
    bool CancellationRequested,
    string? FailureMessage,
    string? GenerationModel,
    string? EmbeddingSpace,
    string? PipelineVersion,
    string? Configuration,
    int ScopeDocumentCount,
    string RequestedByName,
    EvaluationMetricsResponse? Metrics,
    string? GenerationProvider = null,
    string? GenerationLabel = null,
    bool? ThinkingEnabled = null,
    decimal? EstimatedMaximumCostUsd = null,
    decimal? ExternalCostUsd = null,
    int ExternalRequests = 0);

/// <summary>Conservative upper-bound cost estimate for an evaluation run (external provider only; local runs cost nothing).</summary>
public sealed record EvaluationCostEstimateResponse(
    string Provider,
    string Model,
    string Label,
    bool ThinkingEnabled,
    bool IsExternal,
    int Questions,
    int MaximumCallsPerQuestion,
    decimal MaximumCostUsd,
    decimal RemainingBudgetUsd,
    bool WithinBudget,
    bool ApiKeyConfigured,
    string Explanation);

public sealed record EvaluationResultResponse(
    Guid Id,
    int Ordinal,
    string Question,
    string Expected,
    string? Category,
    string? Language,
    string ActualStatus,
    string? Answer,
    IReadOnlyList<ExpectedDocumentResponse> ExpectedDocuments,
    IReadOnlyList<ExpectedDocumentResponse> CitedDocuments,
    bool? OutcomeCorrect,
    bool? RetrievalHit,
    double? CitationPrecision,
    int RequiredTermsFound,
    int RequiredTermsTotal,
    int ForbiddenTermsFound,
    string Verdict,
    string? Error,
    int LatencyMs,
    string? HumanVerdict,
    string? HumanNotes,
    string? ReviewedByName,
    DateTimeOffset? ReviewedAtUtc);

/// <param name="HumanVerdict">Correct, PartiallyCorrect, Incorrect, Unsupported — or null to clear the review.</param>
public sealed record ReviewEvaluationResultRequest([StringLength(20)] string? HumanVerdict, [StringLength(1000)] string? Notes);

public sealed record MetricDeltaResponse(string Name, string Source, double? Baseline, double? Candidate, double? Delta, string Unit);

public sealed record CaseChangeResponse(int Ordinal, string Question, string BaselineVerdict, string CandidateVerdict);

/// <param name="Comparable">False when the runs used different dataset versions: no metric deltas are computed.</param>
/// <param name="Differences">Configuration differences that make the comparison less fair (model, embeddings, pipeline, settings, scope).</param>
public sealed record EvaluationComparisonResponse(
    EvaluationRunResponse Baseline,
    EvaluationRunResponse Candidate,
    bool Comparable,
    IReadOnlyList<string> Blocking,
    IReadOnlyList<string> Differences,
    IReadOnlyList<MetricDeltaResponse> Metrics,
    IReadOnlyList<CaseChangeResponse> CaseChanges);

public sealed record DailyUsageResponse(DateOnly Date, int Questions, int Answered, int InsufficientEvidence, int Errors);

public sealed record CitedDocumentUsageResponse(Guid DocumentId, string Title, int Citations, int Answers);

/// <summary>
/// Aggregate assistant usage. Contains counts only — never questions, answers or who asked what. Small counts are
/// shown as they are; the page states that they describe the whole organization's usage.
/// </summary>
public sealed record AssistantAnalyticsResponse(
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    int Questions,
    int Answered,
    int InsufficientEvidence,
    int ClarificationNeeded,
    int Conflict,
    int Unavailable,
    int Rejected,
    int Conversational,
    int FeedbackHelpful,
    int FeedbackNotHelpful,
    int ActiveUsers,
    int? LatencyMedianMs,
    int? LatencyP95Ms,
    IReadOnlyList<DailyUsageResponse> Daily,
    IReadOnlyList<CitedDocumentUsageResponse> MostCited);
