namespace SecurityPolicy.Contracts.Ai;

// ---------------- Status ----------------

/// <summary>Whether AI features can be used. Messages are safe for every signed-in user (no endpoints or secrets).</summary>
public sealed record AiAvailabilityResponse(
    bool Enabled,
    bool AssistantAvailable,
    string State,
    string Message,
    bool UsesTestProviders,
    string Mode = "Local",
    string? GenerationLabel = null,
    bool ExternalProcessing = false);

/// <summary>Administrator view of one provider (never includes credentials).</summary>
public sealed record AiProviderStatusResponse(
    string Role,
    string Provider,
    string Model,
    bool Reachable,
    bool ModelInstalled,
    string State,
    string Message,
    bool IsLocal,
    bool IsTestProvider);

public sealed record AiStatusResponse(
    bool Enabled,
    AiProviderStatusResponse Embedding,
    AiProviderStatusResponse Generation,
    string EmbeddingSpace,
    int EmbeddingDimensions,
    int EmbeddingMaxInputTokens,
    int GenerationContextTokens,
    bool IndexingWorkerEnabled,
    bool AutoIndexPublishedResults,
    DateTimeOffset CheckedAtUtc);

// ---------------- Indexing ----------------

public sealed record IndexingSummaryResponse(
    string EmbeddingSpace,
    int CurrentVersions,
    int IndexedVersions,
    int VersionsRequiringIndexing,
    int OutdatedVersions,
    int IndexedChunks,
    int RetrievableChunks,
    int PendingJobs,
    int RunningJobs,
    int FailedJobs,
    int BatchMaximumSize);

public sealed record IndexingJobActions(bool CanRetry, bool CanCancel);

public sealed record IndexingJobResponse(
    Guid Id,
    Guid DocumentId,
    string DocumentTitle,
    Guid DocumentVersionId,
    int VersionNumber,
    bool IsCurrentVersion,
    int Generation,
    string EmbeddingSpace,
    string Trigger,
    string Status,
    int AttemptCount,
    int MaximumAttempts,
    int ChunkCount,
    int EmbeddedCount,
    int ReusedCount,
    long InputTokenCount,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    double? DurationSeconds,
    string? FailureCode,
    string? SafeFailureMessage,
    string RequestedBy,
    IndexingJobActions Actions);

/// <summary>Index state of the current version of one document.</summary>
public sealed record IndexingVersionResponse(
    Guid DocumentId,
    string DocumentTitle,
    string CategoryName,
    Guid DocumentVersionId,
    int VersionNumber,
    int? Generation,
    int ChunkCount,
    int EmbeddedChunks,
    string State,
    bool Outdated,
    Guid? LatestJobId,
    string? LatestJobStatus,
    bool CanIndex);

public sealed record IndexingBatchRequest(int BatchSize, string Mode);

public sealed record IndexingBatchResponse(int Scheduled, int RemainingEligible, string Mode);

// ---------------- Retrieval diagnostics (administrators) ----------------

/// <param name="UseQueryUnderstanding">Interpret the question with the local model first, exactly as the assistant does.</param>
public sealed record RetrievalDiagnosticsRequest(string Question, bool UseQueryUnderstanding = false);

/// <summary>How query understanding interpreted a question (shown to administrators in diagnostics).</summary>
public sealed record QueryInterpretationResponse(
    string Intent,
    string Task,
    string StandaloneQuestion,
    IReadOnlyList<string> SearchQueries,
    IReadOnlyList<string> FocusDocuments,
    string AnswerLanguage,
    bool Broad,
    bool AsksForMetadata,
    bool UsedModel,
    double Milliseconds);

public sealed record RetrievalCandidateResponse(
    int FinalRank,
    Guid ChunkId,
    Guid DocumentId,
    string DocumentTitle,
    int VersionNumber,
    int ChunkIndex,
    string SourceReference,
    string? SectionPath,
    string Excerpt,
    int? SemanticRank,
    double? SemanticSimilarity,
    int? LexicalRank,
    double? LexicalScore,
    int? IdentifierRank,
    string? IdentifierMatch,
    double FusedScore,
    double NoiseMultiplier,
    string? NoiseReason,
    bool Selected,
    string? SelectionReason);

public sealed record RetrievalDiagnosticsResponse(
    string Question,
    IReadOnlyList<string> DetectedIdentifiers,
    string DetectedLanguage,
    string EmbeddingSpace,
    bool SemanticSearchUsed,
    string SemanticStrategy,
    string? SemanticUnavailableReason,
    int AuthorizedDocuments,
    int AuthorizedChunks,
    int EmbeddedAuthorizedChunks,
    double EmbeddingMilliseconds,
    double SemanticMilliseconds,
    double LexicalMilliseconds,
    double IdentifierMilliseconds,
    double TotalMilliseconds,
    int ContextTokenBudget,
    int SelectedEstimatedTokens,
    IReadOnlyList<RetrievalCandidateResponse> Candidates,
    QueryInterpretationResponse? Interpretation = null,
    IReadOnlyList<string>? FocusDocuments = null);

// ---------------- Assistant ----------------

public sealed record ConversationSummaryResponse(Guid Id, string Title, DateTimeOffset CreatedAtUtc, DateTimeOffset LastActivityAtUtc, int MessageCount);

public sealed record CreateConversationRequest(string? Title);

public sealed record RenameConversationRequest(string Title);

public sealed record AskQuestionRequest(string Question);

public sealed record AnswerFeedbackRequest(string Feedback);

/// <summary>One block of a validated answer. Text is plain text with optional **bold** markers; it is never HTML.</summary>
/// <param name="Kind">paragraph | heading | bullet | numbered | table (table rows are lines, cells separated by " | ").</param>
public sealed record AnswerPartResponse(string Text, IReadOnlyList<string> Citations, string Kind = AnswerPartKinds.Paragraph);

public static class AnswerPartKinds
{
    public const string Paragraph = "paragraph";
    public const string Heading = "heading";
    public const string Bullet = "bullet";
    public const string Numbered = "numbered";
    public const string Table = "table";

    public static readonly IReadOnlyList<string> All = [Paragraph, Heading, Bullet, Numbered, Table];
}

/// <summary>
/// A citation as shown to the current user. When the source is no longer accessible (permission revoked, archived,
/// replaced) <see cref="Available"/> is false and no title, location or text is returned.
/// </summary>
public sealed record CitationResponse(
    Guid Id,
    string Label,
    bool Available,
    string? UnavailableReason,
    Guid? DocumentId,
    string? DocumentTitle,
    int? VersionNumber,
    string? DeclaredVersion,
    string? DeclaredIdentifier,
    string? SourceReference,
    string? SectionPath,
    int? StartPage,
    int? EndPage,
    bool IsCurrentVersion,
    bool SupportVerified,
    string? PublicationIdentifier = null,
    bool IsOcrDerived = false,
    double? OcrConfidence = null);

public sealed record ConversationMessageResponse(
    Guid Id,
    int Sequence,
    string Role,
    string? Status,
    string Content,
    IReadOnlyList<AnswerPartResponse> Parts,
    IReadOnlyList<CitationResponse> Citations,
    bool Hidden,
    string? HiddenReason,
    string Feedback,
    DateTimeOffset CreatedAtUtc,
    bool FromTestProvider,
    string? GeneratedBy = null);

public sealed record ConversationResponse(
    Guid Id,
    string Title,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset LastActivityAtUtc,
    IReadOnlyList<ConversationMessageResponse> Messages);

public sealed record AskQuestionResponse(Guid ConversationId, ConversationMessageResponse Question, ConversationMessageResponse Answer);

/// <summary>Authorized source preview for one citation: the exact stored text of the cited span.</summary>
public sealed record EvidencePreviewResponse(
    Guid CitationId,
    string Label,
    Guid DocumentId,
    string DocumentTitle,
    string? CategoryName,
    int VersionNumber,
    bool IsCurrentVersion,
    string? DeclaredIdentifier,
    string? DeclaredVersion,
    string FileType,
    string SourceReference,
    string? SectionPath,
    int? StartPage,
    int? EndPage,
    int? FirstParagraph,
    int? LastParagraph,
    string Excerpt,
    bool ExcerptVerified,
    bool CanDownload,
    Guid DocumentVersionId,
    string? PublicationIdentifier = null,
    bool IsOcrDerived = false,
    double? OcrConfidence = null);
