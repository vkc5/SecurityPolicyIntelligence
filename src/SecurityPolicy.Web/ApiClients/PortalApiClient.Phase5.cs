using System.Globalization;
using SecurityPolicy.Contracts.Ai;
using SecurityPolicy.Contracts.Auth;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Contracts.Evaluation;
using SecurityPolicy.Contracts.Notifications;
using SecurityPolicy.Contracts.Search;

namespace SecurityPolicy.Web.ApiClients;

/// <summary>Phase 5 endpoints: MFA, notifications, bookmarks, version comparison, search and AI evaluation.</summary>
public sealed partial class PortalApiClient
{
    private static string Number(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

    // ---- Two-factor authentication (own account) ----
    public Task<ApiResult<MfaStatusResponse>> GetMfaStatusAsync(CancellationToken ct) =>
        SendAsync<MfaStatusResponse>(HttpMethod.Get, "api/v1/profile/mfa", null, ct);

    public Task<ApiResult<MfaSetupResponse>> BeginMfaSetupAsync(string currentPassword, CancellationToken ct) =>
        SendAsync<MfaSetupResponse>(HttpMethod.Post, "api/v1/profile/mfa/setup", new MfaSetupRequest(currentPassword), ct);

    public Task<ApiResult<MfaSetupResponse>> GetPendingMfaSetupAsync(CancellationToken ct) =>
        SendAsync<MfaSetupResponse>(HttpMethod.Get, "api/v1/profile/mfa/setup", null, ct);

    public Task<ApiResult<MfaRecoveryCodesResponse>> ConfirmMfaSetupAsync(string code, CancellationToken ct) =>
        SendAsync<MfaRecoveryCodesResponse>(HttpMethod.Post, "api/v1/profile/mfa/setup/confirm", new MfaConfirmRequest(code), ct);

    public Task<ApiResult<bool>> DisableMfaAsync(MfaVerifyRequest request, CancellationToken ct) =>
        SendAsync<bool>(HttpMethod.Post, "api/v1/profile/mfa/disable", request, ct);

    public Task<ApiResult<MfaRecoveryCodesResponse>> RegenerateRecoveryCodesAsync(MfaVerifyRequest request, CancellationToken ct) =>
        SendAsync<MfaRecoveryCodesResponse>(HttpMethod.Post, "api/v1/profile/mfa/recovery-codes", request, ct);

    public Task<ApiResult<bool>> ResetUserMfaAsync(Guid userId, AdminMfaResetRequest request, CancellationToken ct) =>
        SendAsync<bool>(HttpMethod.Post, $"api/v1/users/{userId:D}/mfa/reset", request, ct);

    // ---- Notifications ----
    public Task<ApiResult<NotificationListResponse>> ListNotificationsAsync(bool unreadOnly, int page, CancellationToken ct) =>
        SendAsync<NotificationListResponse>(HttpMethod.Get, Query("api/v1/notifications", new()
        {
            ["unreadOnly"] = unreadOnly ? "true" : null,
            ["page"] = Number(page)
        }), null, ct);

    public Task<ApiResult<UnreadCountResponse>> GetUnreadNotificationCountAsync(CancellationToken ct) =>
        SendAsync<UnreadCountResponse>(HttpMethod.Get, "api/v1/notifications/unread-count", null, ct);

    public Task<ApiResult<NotificationResponse>> OpenNotificationAsync(Guid id, CancellationToken ct) =>
        SendAsync<NotificationResponse>(HttpMethod.Post, $"api/v1/notifications/{id:D}/open", null, ct);

    public Task<ApiResult<bool>> MarkNotificationAsync(Guid id, bool read, CancellationToken ct) =>
        SendAsync<bool>(HttpMethod.Post, $"api/v1/notifications/{id:D}/read-state", new MarkNotificationRequest(read), ct);

    public Task<ApiResult<UnreadCountResponse>> MarkAllNotificationsReadAsync(CancellationToken ct) =>
        SendAsync<UnreadCountResponse>(HttpMethod.Post, "api/v1/notifications/read-all", null, ct);

    public Task<ApiResult<NotificationPreferencesResponse>> GetNotificationPreferencesAsync(CancellationToken ct) =>
        SendAsync<NotificationPreferencesResponse>(HttpMethod.Get, "api/v1/notifications/preferences", null, ct);

    public Task<ApiResult<NotificationPreferencesResponse>> UpdateNotificationPreferencesAsync(UpdateNotificationPreferencesRequest request, CancellationToken ct) =>
        SendAsync<NotificationPreferencesResponse>(HttpMethod.Put, "api/v1/notifications/preferences", request, ct);

    // ---- Bookmarks ----
    public Task<ApiResult<PagedResponse<BookmarkResponse>>> ListBookmarksAsync(int page, CancellationToken ct) =>
        SendAsync<PagedResponse<BookmarkResponse>>(HttpMethod.Get, Query("api/v1/bookmarks", new() { ["page"] = Number(page) }), null, ct);

    public Task<ApiResult<bool>> AddBookmarkAsync(Guid documentId, CancellationToken ct) =>
        SendAsync<bool>(HttpMethod.Put, $"api/v1/documents/{documentId:D}/bookmark", null, ct);

    public Task<ApiResult<bool>> RemoveBookmarkAsync(Guid documentId, CancellationToken ct) =>
        SendAsync<bool>(HttpMethod.Delete, $"api/v1/documents/{documentId:D}/bookmark", null, ct);

    // ---- Version comparison ----
    public Task<ApiResult<VersionComparisonResponse>> CompareVersionsAsync(Guid documentId, Guid from, Guid to, bool changesOnly, int page,
        int? change, CancellationToken ct) =>
        SendAsync<VersionComparisonResponse>(HttpMethod.Get, Query($"api/v1/documents/{documentId:D}/compare", new()
        {
            ["from"] = from.ToString("D"),
            ["to"] = to.ToString("D"),
            ["changesOnly"] = changesOnly ? "true" : null,
            ["page"] = Number(page),
            ["change"] = change is null ? null : Number(change)
        }), null, ct, longRunning: true);

    public Task<ApiResult<ChangeSummaryResponse>> SummarizeChangesAsync(Guid documentId, Guid from, Guid to, CancellationToken ct) =>
        SendAsync<ChangeSummaryResponse>(HttpMethod.Post, Query($"api/v1/documents/{documentId:D}/compare/summary", new()
        {
            ["from"] = from.ToString("D"),
            ["to"] = to.ToString("D")
        }), null, ct, longRunning: true);

    // ---- Search ----
    public Task<ApiResult<SearchResponse>> SearchAsync(SearchCriteria criteria, CancellationToken ct) =>
        SendAsync<SearchResponse>(HttpMethod.Get, Query("api/v1/search", new()
        {
            ["q"] = criteria.Q,
            ["mode"] = criteria.Mode,
            ["categoryId"] = criteria.CategoryId?.ToString("D"),
            ["format"] = criteria.Format,
            ["language"] = criteria.Language,
            ["updatedFrom"] = criteria.UpdatedFrom?.ToString("O", CultureInfo.InvariantCulture),
            ["updatedTo"] = criteria.UpdatedTo?.ToString("O", CultureInfo.InvariantCulture),
            ["identifier"] = criteria.Identifier,
            ["status"] = criteria.Status,
            ["processing"] = criteria.Processing,
            ["sort"] = criteria.Sort,
            ["page"] = Number(criteria.Page)
        }), null, ct, longRunning: true);

    // ---- AI evaluation (administrators) ----
    public Task<ApiResult<IReadOnlyList<EvaluationDatasetSummaryResponse>>> ListEvaluationDatasetsAsync(CancellationToken ct) =>
        SendAsync<IReadOnlyList<EvaluationDatasetSummaryResponse>>(HttpMethod.Get, "api/v1/admin/evaluation/datasets", null, ct);

    public Task<ApiResult<EvaluationDatasetResponse>> GetEvaluationDatasetAsync(Guid id, CancellationToken ct) =>
        SendAsync<EvaluationDatasetResponse>(HttpMethod.Get, $"api/v1/admin/evaluation/datasets/{id:D}", null, ct);

    public Task<ApiResult<EvaluationDatasetResponse>> CreateEvaluationDatasetAsync(CreateEvaluationDatasetRequest request, CancellationToken ct) =>
        SendAsync<EvaluationDatasetResponse>(HttpMethod.Post, "api/v1/admin/evaluation/datasets", request, ct, longRunning: true);

    public Task<ApiResult<PagedResponse<EvaluationRunResponse>>> ListEvaluationRunsAsync(int page, CancellationToken ct) =>
        SendAsync<PagedResponse<EvaluationRunResponse>>(HttpMethod.Get, Query("api/v1/admin/evaluation/runs", new() { ["page"] = Number(page) }), null, ct);

    public Task<ApiResult<EvaluationRunResponse>> GetEvaluationRunAsync(Guid id, CancellationToken ct) =>
        SendAsync<EvaluationRunResponse>(HttpMethod.Get, $"api/v1/admin/evaluation/runs/{id:D}", null, ct);

    public Task<ApiResult<EvaluationRunResponse>> StartEvaluationRunAsync(StartEvaluationRunRequest request, CancellationToken ct) =>
        SendAsync<EvaluationRunResponse>(HttpMethod.Post, "api/v1/admin/evaluation/runs", request, ct);

    public Task<ApiResult<EvaluationCostEstimateResponse>> EstimateEvaluationRunAsync(Guid datasetId, string? provider, bool? thinking, CancellationToken ct) =>
        SendAsync<EvaluationCostEstimateResponse>(HttpMethod.Get, Query($"api/v1/admin/evaluation/datasets/{datasetId:D}/estimate", new()
        {
            ["provider"] = provider,
            ["thinking"] = thinking?.ToString(CultureInfo.InvariantCulture).ToLowerInvariant()
        }), null, ct);

    // ---- Hybrid AI: provider settings, connection tests, usage (administrators) ----
    public Task<ApiResult<AiProviderSettingsResponse>> GetAiProviderSettingsAsync(CancellationToken ct) =>
        SendAsync<AiProviderSettingsResponse>(HttpMethod.Get, "api/v1/ai/provider/settings", null, ct);

    public Task<ApiResult<AiProviderSettingsResponse>> UpdateAiProviderSettingsAsync(UpdateAiProviderSettingsRequest request, CancellationToken ct) =>
        SendAsync<AiProviderSettingsResponse>(HttpMethod.Put, "api/v1/ai/provider/settings", request, ct, longRunning: true);

    public Task<ApiResult<AiConnectionTestResponse>> TestAiProviderAsync(AiConnectionTestRequest request, CancellationToken ct) =>
        SendAsync<AiConnectionTestResponse>(HttpMethod.Post, "api/v1/ai/provider/test", request, ct, longRunning: true);

    public Task<ApiResult<AiUsageDashboardResponse>> GetAiUsageAsync(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct) =>
        SendAsync<AiUsageDashboardResponse>(HttpMethod.Get, Query("api/v1/ai/provider/usage", new()
        {
            ["from"] = from?.ToString("O", CultureInfo.InvariantCulture),
            ["to"] = to?.ToString("O", CultureInfo.InvariantCulture)
        }), null, ct);

    public Task<ApiResult<EvaluationRunResponse>> CancelEvaluationRunAsync(Guid id, CancellationToken ct) =>
        SendAsync<EvaluationRunResponse>(HttpMethod.Post, $"api/v1/admin/evaluation/runs/{id:D}/cancel", null, ct);

    public Task<ApiResult<PagedResponse<EvaluationResultResponse>>> ListEvaluationResultsAsync(Guid runId, string? verdict, string? review, int page,
        CancellationToken ct) =>
        SendAsync<PagedResponse<EvaluationResultResponse>>(HttpMethod.Get, Query($"api/v1/admin/evaluation/runs/{runId:D}/results", new()
        {
            ["verdict"] = verdict,
            ["review"] = review,
            ["page"] = Number(page)
        }), null, ct);

    public Task<ApiResult<EvaluationResultResponse>> ReviewEvaluationResultAsync(Guid resultId, ReviewEvaluationResultRequest request, CancellationToken ct) =>
        SendAsync<EvaluationResultResponse>(HttpMethod.Put, $"api/v1/admin/evaluation/results/{resultId:D}/review", request, ct);

    public Task<ApiResult<EvaluationComparisonResponse>> CompareEvaluationRunsAsync(Guid baseline, Guid candidate, CancellationToken ct) =>
        SendAsync<EvaluationComparisonResponse>(HttpMethod.Get, Query("api/v1/admin/evaluation/compare", new()
        {
            ["baseline"] = baseline.ToString("D"),
            ["candidate"] = candidate.ToString("D")
        }), null, ct);

    public Task<ApiResult<AssistantAnalyticsResponse>> GetAssistantAnalyticsAsync(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct) =>
        SendAsync<AssistantAnalyticsResponse>(HttpMethod.Get, Query("api/v1/admin/evaluation/analytics", new()
        {
            ["from"] = from?.ToString("O", CultureInfo.InvariantCulture),
            ["to"] = to?.ToString("O", CultureInfo.InvariantCulture)
        }), null, ct);

    public Task<ApiResult<ApiDownload>> ExportEvaluationResultsAsync(Guid runId, CancellationToken ct) =>
        DownloadPathAsync($"api/v1/admin/evaluation/runs/{runId:D}/results.csv", ct);

    public Task<ApiResult<ApiDownload>> ExportAssistantAnalyticsAsync(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct) =>
        DownloadPathAsync(Query("api/v1/admin/evaluation/analytics.csv", new()
        {
            ["from"] = from?.ToString("O", CultureInfo.InvariantCulture),
            ["to"] = to?.ToString("O", CultureInfo.InvariantCulture)
        }), ct);

    private async Task<ApiResult<ApiDownload>> DownloadPathAsync(string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        HttpResponseMessage response = await SendRawAsync(request, HttpCompletionOption.ResponseHeadersRead, longRunning: true, ct);
        if (!response.IsSuccessStatusCode)
        {
            using (response)
            {
                return ApiResult<ApiDownload>.Failure(await ProblemReader.ReadAsync(response, ct));
            }
        }

        return ApiResult<ApiDownload>.Success(new ApiDownload(response, await response.Content.ReadAsStreamAsync(ct)));
    }
}

public sealed record SearchCriteria(
    string? Q, string? Mode, Guid? CategoryId, string? Format, string? Language, DateTimeOffset? UpdatedFrom, DateTimeOffset? UpdatedTo,
    string? Identifier, string? Status, string? Processing, string? Sort, int Page);
