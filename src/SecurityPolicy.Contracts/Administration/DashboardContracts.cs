namespace SecurityPolicy.Contracts.Administration;

/// <summary>A document in a dashboard list (title is shown only because the caller can read the document).</summary>
public sealed record DashboardDocumentResponse(Guid Id, string Title, string CategoryName, string Classification, int? VersionNumber, DateTimeOffset AtUtc);

public sealed record DashboardCountResponse(string Name, int Count);

/// <summary>
/// Phase 5 administrator dashboard figures. Every value is counted from stored records; nothing is estimated. There is
/// no health monitoring: <see cref="AiEnabled"/> is configuration, not a liveness check.
/// </summary>
public sealed record AdminDashboardDetailsResponse(
    int DocumentVersions,
    int RestrictedDocuments,
    int ConfidentialDocuments,
    IReadOnlyList<DashboardDocumentResponse> RecentlyUploaded,
    IReadOnlyList<DashboardDocumentResponse> RecentlyUpdated,
    int Administrators,
    int Employees,
    int UsersWithMfa,
    int VersionsWithOcr,
    int OcrPartialOrFailed,
    int IndexedVersions,
    int IndexingPending,
    int IndexingFailed,
    bool AiEnabled,
    string? GenerationModel,
    string? EmbeddingModel,
    int AnswersLast7Days,
    int EvaluationDatasets,
    DashboardEvaluationRunResponse? LatestEvaluationRun,
    IReadOnlyList<DashboardCountResponse> SecurityEventsLast7Days);

public sealed record DashboardEvaluationRunResponse(Guid Id, string DatasetName, int DatasetVersion, string? Label, string Status,
    DateTimeOffset CreatedAtUtc, int CompletedCases, int TotalCases);

public sealed record DashboardConversationResponse(Guid Id, string Title, DateTimeOffset LastActivityAtUtc);

/// <summary>Phase 5 employee dashboard. Everything is filtered by the caller's current access.</summary>
public sealed record EmployeeDashboardDetailsResponse(
    IReadOnlyList<DashboardDocumentResponse> RecentlyUpdated,
    IReadOnlyList<DashboardCountResponse> Categories,
    IReadOnlyList<DashboardConversationResponse> RecentConversations,
    IReadOnlyList<DashboardDocumentResponse> Bookmarks,
    int BookmarkCount,
    int UnreadNotifications,
    bool AssistantEnabled);
