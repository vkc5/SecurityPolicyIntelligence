using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using SecurityPolicy.Contracts.Administration;
using SecurityPolicy.Contracts.Ai;
using SecurityPolicy.Contracts.Auth;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Contracts.Processing;
using SecurityPolicy.Contracts.Users;

namespace SecurityPolicy.Web.ApiClients;

public sealed record FileUpload(Stream Content, string FileName, string? ContentType);

/// <summary>Result of the first sign-in step: a session, or a two-factor challenge (never both).</summary>
public sealed record LoginStep(LoginResponse? Session, MfaChallengeResponse? Challenge);

/// <summary>A streamed download. Dispose it after the response body has been written.</summary>
public sealed class ApiDownload(HttpResponseMessage response, Stream content) : IAsyncDisposable
{
    public Stream Content { get; } = content;
    public string ContentType { get; } = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
    public string FileName { get; } = response.Content.Headers.ContentDisposition?.FileNameStar
        ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"') ?? "document";
    public long? Length { get; } = response.Content.Headers.ContentLength;
    public string? Sha256 { get; } = response.Headers.TryGetValues("X-Content-SHA256", out var values) ? values.FirstOrDefault() : null;

    public async ValueTask DisposeAsync()
    {
        await Content.DisposeAsync();
        response.Dispose();
    }
}

/// <summary>
/// Typed client for every business endpoint. MVC never talks to PostgreSQL; all authorization decisions are
/// made by the API, which receives the caller's server-held session token.
/// </summary>
public sealed partial class PortalApiClient(HttpClient http, IOptions<ApiOptions> options, ILogger<PortalApiClient> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    // ---- Authentication (anonymous) ----
    /// <summary>Signs in. For accounts with two-factor authentication the API returns 202 with a challenge and no session.</summary>
    public async Task<ApiResult<LoginStep>> LoginAsync(LoginRequest request, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "api/v1/auth/login") { Content = JsonContent.Create(request, options: Json) };
        message.Options.Set(new HttpRequestOptionsKey<bool>(ApiSessionTokenHandler.AnonymousOption), true);
        using HttpResponseMessage response = await SendRawAsync(message, HttpCompletionOption.ResponseContentRead, longRunning: false, ct);
        if (response.StatusCode == HttpStatusCode.Accepted)
        {
            MfaChallengeResponse? challenge = await response.Content.ReadFromJsonAsync<MfaChallengeResponse>(Json, ct);
            return challenge is null
                ? throw new ApiUnavailableException("The service returned an empty response.")
                : ApiResult<LoginStep>.Success(new LoginStep(null, challenge));
        }

        ApiResult<LoginResponse> session = await ReadAsync<LoginResponse>(response, "api/v1/auth/login", ct);
        return session.Succeeded ? ApiResult<LoginStep>.Success(new LoginStep(session.Value, null)) : ApiResult<LoginStep>.Failure(session.Problem!);
    }

    public Task<ApiResult<LoginResponse>> CompleteMfaLoginAsync(MfaLoginRequest request, CancellationToken ct) =>
        SendAsync<LoginResponse>(HttpMethod.Post, "api/v1/auth/login/mfa", request, ct, anonymous: true);

    public Task<ApiResult<bool>> ForgotPasswordAsync(string email, CancellationToken ct) =>
        SendAsync<bool>(HttpMethod.Post, "api/v1/auth/forgot-password", new ForgotPasswordRequest(email), ct, anonymous: true, longRunning: true);

    public Task<ApiResult<bool>> ResetPasswordAsync(ResetPasswordRequest request, CancellationToken ct) =>
        SendAsync<bool>(HttpMethod.Post, "api/v1/auth/reset-password", request, ct, anonymous: true);

    public Task<ApiResult<InvitationInfoResponse>> ValidateInvitationAsync(TokenValidationRequest request, CancellationToken ct) =>
        SendAsync<InvitationInfoResponse>(HttpMethod.Post, "api/v1/auth/invitations/validate", request, ct, anonymous: true);

    public Task<ApiResult<bool>> AcceptInvitationAsync(AcceptInvitationRequest request, CancellationToken ct) =>
        SendAsync<bool>(HttpMethod.Post, "api/v1/auth/invitations/accept", request, ct, anonymous: true);

    public Task<ApiResult<bool>> ConfirmEmailAsync(ConfirmEmailRequest request, CancellationToken ct) =>
        SendAsync<bool>(HttpMethod.Post, "api/v1/auth/confirm-email", request, ct, anonymous: true);

    public Task<ApiResult<PasswordPolicyResponse>> GetPasswordPolicyAsync(CancellationToken ct) =>
        SendAsync<PasswordPolicyResponse>(HttpMethod.Get, "api/v1/auth/password-policy", null, ct, anonymous: true);

    /// <summary>Validates a specific token (used by cookie validation before the ticket is the current one).</summary>
    public Task<ApiResult<CurrentUserResponse>> GetSessionAsync(string token, CancellationToken ct) =>
        SendAsync<CurrentUserResponse>(HttpMethod.Get, "api/v1/auth/session", null, ct, explicitToken: token);

    public async Task LogoutAsync(string token, CancellationToken ct)
    {
        try
        {
            await SendAsync<bool>(HttpMethod.Post, "api/v1/auth/logout", null, ct, explicitToken: token);
        }
        catch (Exception exception) when (exception is ApiSessionExpiredException or ApiUnavailableException)
        {
            // The local session is cleared regardless; an already-invalid API session needs no revocation.
        }
    }

    // ---- Profile ----
    public Task<ApiResult<ProfileResponse>> GetProfileAsync(CancellationToken ct) =>
        SendAsync<ProfileResponse>(HttpMethod.Get, "api/v1/profile", null, ct);

    public Task<ApiResult<ProfileResponse>> UpdateProfileAsync(UpdateProfileRequest request, CancellationToken ct) =>
        SendAsync<ProfileResponse>(HttpMethod.Put, "api/v1/profile", request, ct);

    public Task<ApiResult<ChangePasswordResponse>> ChangePasswordAsync(ChangePasswordRequest request, CancellationToken ct) =>
        SendAsync<ChangePasswordResponse>(HttpMethod.Post, "api/v1/profile/change-password", request, ct);

    public Task<ApiResult<EmailDispatchResponse>> SendEmailVerificationAsync(CancellationToken ct) =>
        SendAsync<EmailDispatchResponse>(HttpMethod.Post, "api/v1/profile/email-verification", null, ct, longRunning: true);

    // ---- Dashboards ----
    public Task<ApiResult<AdminDashboardResponse>> GetAdminDashboardAsync(CancellationToken ct) =>
        SendAsync<AdminDashboardResponse>(HttpMethod.Get, "api/v1/dashboard/administrator", null, ct);

    public Task<ApiResult<EmployeeDashboardResponse>> GetEmployeeDashboardAsync(CancellationToken ct) =>
        SendAsync<EmployeeDashboardResponse>(HttpMethod.Get, "api/v1/dashboard/employee", null, ct);

    // ---- Users (administrator) ----
    public Task<ApiResult<PagedResponse<UserSummaryResponse>>> ListUsersAsync(string? search, string? role, string? status,
        string? sort, string? direction, int page, CancellationToken ct) =>
        SendAsync<PagedResponse<UserSummaryResponse>>(HttpMethod.Get, Query("api/v1/users", new()
        {
            ["search"] = search,
            ["role"] = role,
            ["status"] = status,
            ["sort"] = sort,
            ["direction"] = direction,
            ["page"] = page.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }), null, ct);

    public Task<ApiResult<IReadOnlyList<UserLookupResponse>>> LookupUsersAsync(string? search, CancellationToken ct) =>
        SendAsync<IReadOnlyList<UserLookupResponse>>(HttpMethod.Get, Query("api/v1/users/lookup", new() { ["search"] = search }), null, ct);

    public Task<ApiResult<UserDetailsResponse>> GetUserAsync(Guid id, CancellationToken ct) =>
        SendAsync<UserDetailsResponse>(HttpMethod.Get, $"api/v1/users/{id:D}", null, ct);

    public Task<ApiResult<CreateUserResponse>> CreateUserAsync(CreateUserRequest request, CancellationToken ct) =>
        SendAsync<CreateUserResponse>(HttpMethod.Post, "api/v1/users", request, ct, longRunning: true);

    public Task<ApiResult<UserDetailsResponse>> UpdateUserAsync(Guid id, UpdateUserRequest request, CancellationToken ct) =>
        SendAsync<UserDetailsResponse>(HttpMethod.Put, $"api/v1/users/{id:D}", request, ct);

    public Task<ApiResult<UserDetailsResponse>> ChangeRoleAsync(Guid id, string role, CancellationToken ct) =>
        SendAsync<UserDetailsResponse>(HttpMethod.Put, $"api/v1/users/{id:D}/role", new ChangeRoleRequest(role), ct);

    public Task<ApiResult<UserDetailsResponse>> ActivateUserAsync(Guid id, CancellationToken ct) =>
        SendAsync<UserDetailsResponse>(HttpMethod.Post, $"api/v1/users/{id:D}/activate", null, ct);

    public Task<ApiResult<UserDetailsResponse>> DeactivateUserAsync(Guid id, CancellationToken ct) =>
        SendAsync<UserDetailsResponse>(HttpMethod.Post, $"api/v1/users/{id:D}/deactivate", null, ct);

    public Task<ApiResult<EmailDispatchResponse>> ResendInvitationAsync(Guid id, CancellationToken ct) =>
        SendAsync<EmailDispatchResponse>(HttpMethod.Post, $"api/v1/users/{id:D}/invitation", null, ct, longRunning: true);

    public Task<ApiResult<EmailDispatchResponse>> SendPasswordResetAsync(Guid id, CancellationToken ct) =>
        SendAsync<EmailDispatchResponse>(HttpMethod.Post, $"api/v1/users/{id:D}/password-reset", null, ct, longRunning: true);

    public Task<ApiResult<IReadOnlyList<RoleResponse>>> ListRolesAsync(CancellationToken ct) =>
        SendAsync<IReadOnlyList<RoleResponse>>(HttpMethod.Get, "api/v1/roles", null, ct);

    // ---- Categories ----
    public Task<ApiResult<IReadOnlyList<CategoryResponse>>> ListCategoriesAsync(CancellationToken ct) =>
        SendAsync<IReadOnlyList<CategoryResponse>>(HttpMethod.Get, "api/v1/categories", null, ct);

    public Task<ApiResult<CategoryResponse>> GetCategoryAsync(Guid id, CancellationToken ct) =>
        SendAsync<CategoryResponse>(HttpMethod.Get, $"api/v1/categories/{id:D}", null, ct);

    public Task<ApiResult<CategoryResponse>> CreateCategoryAsync(CategoryRequest request, CancellationToken ct) =>
        SendAsync<CategoryResponse>(HttpMethod.Post, "api/v1/categories", request, ct);

    public Task<ApiResult<CategoryResponse>> UpdateCategoryAsync(Guid id, CategoryRequest request, CancellationToken ct) =>
        SendAsync<CategoryResponse>(HttpMethod.Put, $"api/v1/categories/{id:D}", request, ct);

    // ---- Documents ----
    public Task<ApiResult<PagedResponse<DocumentSummaryResponse>>> ListDocumentsAsync(string? search, Guid? categoryId,
        string? classification, string? status, string? sort, string? direction, int page, CancellationToken ct) =>
        SendAsync<PagedResponse<DocumentSummaryResponse>>(HttpMethod.Get, Query("api/v1/documents", new()
        {
            ["search"] = search,
            ["categoryId"] = categoryId?.ToString("D"),
            ["classification"] = classification,
            ["status"] = status,
            ["sort"] = sort,
            ["direction"] = direction,
            ["page"] = page.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }), null, ct);

    public Task<ApiResult<DocumentDetailsResponse>> GetDocumentAsync(Guid id, CancellationToken ct) =>
        SendAsync<DocumentDetailsResponse>(HttpMethod.Get, $"api/v1/documents/{id:D}", null, ct);

    public Task<ApiResult<DocumentDetailsResponse>> CreateDocumentAsync(string title, string? description, Guid categoryId,
        string classification, string? changeNote, FileUpload file, CancellationToken ct,
        string? publicationIdentifier = null, string? alternativeIdentifiers = null)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(title), "Title" },
            { new StringContent(description ?? string.Empty), "Description" },
            { new StringContent(categoryId.ToString("D")), "CategoryId" },
            { new StringContent(classification), "Classification" },
            { new StringContent(changeNote ?? string.Empty), "ChangeNote" },
            { new StringContent(publicationIdentifier ?? string.Empty), "PublicationIdentifier" },
            { new StringContent(alternativeIdentifiers ?? string.Empty), "AlternativeIdentifiers" }
        };
        AddFile(form, file);
        return SendContentAsync<DocumentDetailsResponse>(HttpMethod.Post, "api/v1/documents", form, ct);
    }

    public Task<ApiResult<DocumentDetailsResponse>> UploadVersionAsync(Guid id, string? changeNote, FileUpload file, CancellationToken ct)
    {
        var form = new MultipartFormDataContent { { new StringContent(changeNote ?? string.Empty), "ChangeNote" } };
        AddFile(form, file);
        return SendContentAsync<DocumentDetailsResponse>(HttpMethod.Post, $"api/v1/documents/{id:D}/versions", form, ct);
    }

    public Task<ApiResult<DocumentDetailsResponse>> UpdateDocumentAsync(Guid id, UpdateDocumentRequest request, CancellationToken ct) =>
        SendAsync<DocumentDetailsResponse>(HttpMethod.Put, $"api/v1/documents/{id:D}", request, ct);

    public Task<ApiResult<DocumentDetailsResponse>> ArchiveDocumentAsync(Guid id, CancellationToken ct) =>
        SendAsync<DocumentDetailsResponse>(HttpMethod.Post, $"api/v1/documents/{id:D}/archive", null, ct);

    public Task<ApiResult<DocumentDetailsResponse>> RestoreDocumentAsync(Guid id, CancellationToken ct) =>
        SendAsync<DocumentDetailsResponse>(HttpMethod.Post, $"api/v1/documents/{id:D}/restore", null, ct);

    public Task<ApiResult<CategoryDeletionImpactResponse>> GetCategoryDeletionImpactAsync(Guid id, CancellationToken ct) =>
        SendAsync<CategoryDeletionImpactResponse>(HttpMethod.Get, $"api/v1/categories/{id:D}/deletion-impact", null, ct);

    public Task<ApiResult<CategoryDeletedResponse>> DeleteCategoryAsync(Guid id, string confirmName, CancellationToken ct) =>
        SendAsync<CategoryDeletedResponse>(HttpMethod.Post, $"api/v1/categories/{id:D}/delete", new DeleteCategoryRequest(confirmName), ct, longRunning: true);

    public Task<ApiResult<DocumentDeletionImpactResponse>> GetDeletionImpactAsync(Guid id, CancellationToken ct) =>
        SendAsync<DocumentDeletionImpactResponse>(HttpMethod.Get, $"api/v1/documents/{id:D}/deletion-impact", null, ct);

    public Task<ApiResult<DocumentDeletedResponse>> DeleteDocumentAsync(Guid id, string confirmTitle, CancellationToken ct) =>
        SendAsync<DocumentDeletedResponse>(HttpMethod.Post, $"api/v1/documents/{id:D}/delete", new DeleteDocumentRequest(confirmTitle), ct, longRunning: true);

    public Task<ApiResult<DocumentPermissionsResponse>> GetPermissionsAsync(Guid id, CancellationToken ct) =>
        SendAsync<DocumentPermissionsResponse>(HttpMethod.Get, $"api/v1/documents/{id:D}/permissions", null, ct);

    public Task<ApiResult<DocumentPermissionsResponse>> GrantPermissionAsync(Guid id, GrantPermissionRequest request, CancellationToken ct) =>
        SendAsync<DocumentPermissionsResponse>(HttpMethod.Post, $"api/v1/documents/{id:D}/permissions", request, ct);

    public Task<ApiResult<DocumentPermissionsResponse>> RevokePermissionAsync(Guid id, Guid permissionId, CancellationToken ct) =>
        SendAsync<DocumentPermissionsResponse>(HttpMethod.Delete, $"api/v1/documents/{id:D}/permissions/{permissionId:D}", null, ct);

    /// <summary>Streams a file from the API without buffering it in memory.</summary>
    public async Task<ApiResult<ApiDownload>> DownloadAsync(Guid id, Guid? versionId, CancellationToken ct)
    {
        string path = versionId is { } v ? $"api/v1/documents/{id:D}/versions/{v:D}/content" : $"api/v1/documents/{id:D}/content";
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

    public Task<ApiResult<DocumentAvailabilityResponse>> GetDocumentAvailabilityAsync(Guid id, CancellationToken ct) =>
        SendAsync<DocumentAvailabilityResponse>(HttpMethod.Get, $"api/v1/documents/{id:D}/availability", null, ct);

    // ---- Document processing (administrator) ----
    // ---- AI assistant (Phase 4) ----
    public Task<ApiResult<AiAvailabilityResponse>> GetAiAvailabilityAsync(CancellationToken ct) =>
        SendAsync<AiAvailabilityResponse>(HttpMethod.Get, "api/v1/assistant/availability", null, ct, longRunning: true);

    public Task<ApiResult<IReadOnlyList<ConversationSummaryResponse>>> ListConversationsAsync(CancellationToken ct) =>
        SendAsync<IReadOnlyList<ConversationSummaryResponse>>(HttpMethod.Get, "api/v1/assistant/conversations", null, ct);

    public Task<ApiResult<ConversationSummaryResponse>> CreateConversationAsync(CancellationToken ct) =>
        SendAsync<ConversationSummaryResponse>(HttpMethod.Post, "api/v1/assistant/conversations", new CreateConversationRequest(null), ct);

    public Task<ApiResult<ConversationResponse>> GetConversationAsync(Guid id, CancellationToken ct) =>
        SendAsync<ConversationResponse>(HttpMethod.Get, $"api/v1/assistant/conversations/{id:D}", null, ct);

    public Task<ApiResult<ConversationSummaryResponse>> RenameConversationAsync(Guid id, string title, CancellationToken ct) =>
        SendAsync<ConversationSummaryResponse>(HttpMethod.Put, $"api/v1/assistant/conversations/{id:D}", new RenameConversationRequest(title), ct);

    public Task<ApiResult<bool>> DeleteConversationAsync(Guid id, CancellationToken ct) =>
        SendAsync<bool>(HttpMethod.Delete, $"api/v1/assistant/conversations/{id:D}", null, ct);

    public Task<ApiResult<AskQuestionResponse>> AskAsync(Guid conversationId, string question, CancellationToken ct) =>
        SendAsync<AskQuestionResponse>(HttpMethod.Post, $"api/v1/assistant/conversations/{conversationId:D}/messages", new AskQuestionRequest(question), ct,
            timeoutSeconds: options.Value.AssistantTimeoutSeconds);

    public Task<ApiResult<bool>> SendFeedbackAsync(Guid messageId, string feedback, CancellationToken ct) =>
        SendAsync<bool>(HttpMethod.Post, $"api/v1/assistant/messages/{messageId:D}/feedback", new AnswerFeedbackRequest(feedback), ct);

    public Task<ApiResult<EvidencePreviewResponse>> GetEvidenceAsync(Guid citationId, CancellationToken ct) =>
        SendAsync<EvidencePreviewResponse>(HttpMethod.Get, $"api/v1/assistant/citations/{citationId:D}", null, ct);

    // ---- AI administration (Phase 4) ----
    public Task<ApiResult<AiStatusResponse>> GetAiStatusAsync(CancellationToken ct) =>
        SendAsync<AiStatusResponse>(HttpMethod.Get, "api/v1/ai/status", null, ct, longRunning: true);

    public Task<ApiResult<IndexingSummaryResponse>> GetIndexingSummaryAsync(CancellationToken ct) =>
        SendAsync<IndexingSummaryResponse>(HttpMethod.Get, "api/v1/ai/indexing/summary", null, ct, longRunning: true);

    public Task<ApiResult<PagedResponse<IndexingVersionResponse>>> ListIndexingVersionsAsync(string? state, string? search, int page, CancellationToken ct) =>
        SendAsync<PagedResponse<IndexingVersionResponse>>(HttpMethod.Get, Query("api/v1/ai/indexing/versions", new()
        {
            ["state"] = state,
            ["search"] = search,
            ["page"] = page.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }), null, ct, longRunning: true);

    public Task<ApiResult<PagedResponse<IndexingJobResponse>>> ListIndexingJobsAsync(string? status, int page, CancellationToken ct) =>
        SendAsync<PagedResponse<IndexingJobResponse>>(HttpMethod.Get, Query("api/v1/ai/indexing/jobs", new()
        {
            ["status"] = status,
            ["page"] = page.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }), null, ct);

    public Task<ApiResult<IndexingJobResponse>> RequestIndexingAsync(Guid versionId, CancellationToken ct) =>
        SendAsync<IndexingJobResponse>(HttpMethod.Post, $"api/v1/ai/indexing/versions/{versionId:D}", null, ct);

    public Task<ApiResult<IndexingJobResponse>> RetryIndexingAsync(Guid jobId, CancellationToken ct) =>
        SendAsync<IndexingJobResponse>(HttpMethod.Post, $"api/v1/ai/indexing/jobs/{jobId:D}/retry", null, ct);

    public Task<ApiResult<IndexingJobResponse>> CancelIndexingAsync(Guid jobId, CancellationToken ct) =>
        SendAsync<IndexingJobResponse>(HttpMethod.Post, $"api/v1/ai/indexing/jobs/{jobId:D}/cancel", null, ct);

    public Task<ApiResult<IndexingBatchResponse>> IndexBatchAsync(int batchSize, string mode, CancellationToken ct) =>
        SendAsync<IndexingBatchResponse>(HttpMethod.Post, "api/v1/ai/indexing/batch", new IndexingBatchRequest(batchSize, mode), ct, longRunning: true);

    public Task<ApiResult<RetrievalDiagnosticsResponse>> DiagnoseRetrievalAsync(string question, bool useQueryUnderstanding, CancellationToken ct) =>
        SendAsync<RetrievalDiagnosticsResponse>(HttpMethod.Post, "api/v1/ai/retrieval/diagnostics", new RetrievalDiagnosticsRequest(question, useQueryUnderstanding), ct, longRunning: true);

    public Task<ApiResult<ProcessingSummaryResponse>> GetProcessingSummaryAsync(CancellationToken ct) =>
        SendAsync<ProcessingSummaryResponse>(HttpMethod.Get, "api/v1/processing/summary", null, ct);

    public Task<ApiResult<PagedResponse<ProcessingVersionRowResponse>>> ListProcessingAsync(string? search, string? status, string? fileType,
        Guid? categoryId, string? scope, string? sort, string? direction, int page, CancellationToken ct) =>
        SendAsync<PagedResponse<ProcessingVersionRowResponse>>(HttpMethod.Get, Query("api/v1/processing/versions", new()
        {
            ["search"] = search,
            ["status"] = status,
            ["fileType"] = fileType,
            ["categoryId"] = categoryId?.ToString("D"),
            ["scope"] = scope,
            ["sort"] = sort,
            ["direction"] = direction,
            ["page"] = page.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }), null, ct);

    public Task<ApiResult<ProcessingVersionDetailsResponse>> GetProcessingVersionAsync(Guid versionId, CancellationToken ct) =>
        SendAsync<ProcessingVersionDetailsResponse>(HttpMethod.Get, $"api/v1/processing/versions/{versionId:D}", null, ct);

    public Task<ApiResult<DocumentProcessingOverviewResponse>> GetDocumentProcessingAsync(Guid documentId, CancellationToken ct) =>
        SendAsync<DocumentProcessingOverviewResponse>(HttpMethod.Get, $"api/v1/processing/documents/{documentId:D}", null, ct);

    /// <summary>action: schedule, retry or reprocess.</summary>
    public Task<ApiResult<ProcessingJobResponse>> RequestProcessingAsync(Guid versionId, string action, CancellationToken ct) =>
        SendAsync<ProcessingJobResponse>(HttpMethod.Post, $"api/v1/processing/versions/{versionId:D}/{action}", null, ct);

    public Task<ApiResult<ProcessingJobResponse>> CancelProcessingAsync(Guid jobId, CancellationToken ct) =>
        SendAsync<ProcessingJobResponse>(HttpMethod.Post, $"api/v1/processing/jobs/{jobId:D}/cancel", null, ct);

    public Task<ApiResult<BackfillPreviewResponse>> GetBackfillPreviewAsync(CancellationToken ct) =>
        SendAsync<BackfillPreviewResponse>(HttpMethod.Get, "api/v1/processing/backfill", null, ct);

    public Task<ApiResult<BackfillResponse>> BackfillAsync(BackfillRequest request, CancellationToken ct) =>
        SendAsync<BackfillResponse>(HttpMethod.Post, "api/v1/processing/backfill", request, ct);

    public Task<ApiResult<TextPreviewResponse>> GetTextPreviewAsync(Guid versionId, int? generation, CancellationToken ct) =>
        SendAsync<TextPreviewResponse>(HttpMethod.Get, Query($"api/v1/processing/versions/{versionId:D}/preview",
            new() { ["generation"] = generation?.ToString(System.Globalization.CultureInfo.InvariantCulture) }), null, ct);

    public Task<ApiResult<ProcessingContentPageResponse<ContentBlockResponse>>> GetContentBlocksAsync(Guid versionId, int? generation, int page, CancellationToken ct) =>
        SendAsync<ProcessingContentPageResponse<ContentBlockResponse>>(HttpMethod.Get, Query($"api/v1/processing/versions/{versionId:D}/blocks", new()
        {
            ["generation"] = generation?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["page"] = page.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["pageSize"] = "25"
        }), null, ct);

    public Task<ApiResult<ProcessingContentPageResponse<ChunkResponse>>> GetChunksAsync(Guid versionId, int? generation, int page, CancellationToken ct) =>
        SendAsync<ProcessingContentPageResponse<ChunkResponse>>(HttpMethod.Get, Query($"api/v1/processing/versions/{versionId:D}/chunks", new()
        {
            ["generation"] = generation?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["page"] = page.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["pageSize"] = "10"
        }), null, ct);

    // ---- Audit and email diagnostics ----
    public Task<ApiResult<PagedResponse<AuditLogResponse>>> ListAuditLogsAsync(string? search, string? action, string? outcome,
        DateTimeOffset? fromUtc, DateTimeOffset? toUtc, string? sort, string? direction, int page, CancellationToken ct) =>
        SendAsync<PagedResponse<AuditLogResponse>>(HttpMethod.Get, Query("api/v1/audit-logs", new()
        {
            ["search"] = search,
            ["action"] = action,
            ["outcome"] = outcome,
            ["fromUtc"] = fromUtc?.ToString("O"),
            ["toUtc"] = toUtc?.ToString("O"),
            ["sort"] = sort,
            ["direction"] = direction,
            ["page"] = page.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }), null, ct);

    public Task<ApiResult<IReadOnlyList<string>>> ListAuditActionsAsync(CancellationToken ct) =>
        SendAsync<IReadOnlyList<string>>(HttpMethod.Get, "api/v1/audit-logs/actions", null, ct);

    public Task<ApiResult<EmailConfigurationStatusResponse>> GetEmailStatusAsync(CancellationToken ct) =>
        SendAsync<EmailConfigurationStatusResponse>(HttpMethod.Get, "api/v1/email-diagnostics", null, ct);

    public Task<ApiResult<EmailDiagnosticsResponse>> RunEmailDiagnosticsAsync(EmailDiagnosticsRequest request, CancellationToken ct) =>
        SendAsync<EmailDiagnosticsResponse>(HttpMethod.Post, "api/v1/email-diagnostics", request, ct, longRunning: true);

    // ---- Plumbing ----
    private async Task<ApiResult<T>> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct,
        bool anonymous = false, bool longRunning = false, string? explicitToken = null, int? timeoutSeconds = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: Json);
        }

        if (anonymous)
        {
            request.Options.Set(new HttpRequestOptionsKey<bool>(ApiSessionTokenHandler.AnonymousOption), true);
        }

        if (explicitToken is not null)
        {
            request.Options.Set(new HttpRequestOptionsKey<string>(ApiSessionTokenHandler.ExplicitTokenOption), explicitToken);
        }

        using HttpResponseMessage response = await SendRawAsync(request, HttpCompletionOption.ResponseContentRead, longRunning, ct, timeoutSeconds);
        return await ReadAsync<T>(response, path, ct);
    }

    private async Task<ApiResult<T>> SendContentAsync<T>(HttpMethod method, string path, HttpContent content, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        using HttpResponseMessage response = await SendRawAsync(request, HttpCompletionOption.ResponseContentRead, longRunning: true, ct);
        return await ReadAsync<T>(response, path, ct);
    }

    private async Task<HttpResponseMessage> SendRawAsync(HttpRequestMessage request, HttpCompletionOption completion,
        bool longRunning, CancellationToken ct, int? timeoutSeconds = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds ?? (longRunning ? options.Value.LongOperationTimeoutSeconds : options.Value.TimeoutSeconds)));
        try
        {
            HttpResponseMessage response = await http.SendAsync(request, completion, timeout.Token);
            if ((int)response.StatusCode >= 500)
            {
                logger.LogWarning("API {Method} {Endpoint} returned HTTP {StatusCode}", request.Method, Endpoint(request), (int)response.StatusCode);
                response.Dispose();
                throw new ApiUnavailableException("The service encountered a problem. Please try again shortly.");
            }

            return response;
        }
        catch (OperationCanceledException exception) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("API {Method} {Endpoint} timed out", request.Method, Endpoint(request));
            throw new ApiUnavailableException("The service did not respond in time. Please try again.", exception);
        }
        catch (HttpRequestException exception)
        {
            logger.LogWarning("API {Method} {Endpoint} could not connect", request.Method, Endpoint(request));
            throw new ApiUnavailableException("The service is currently unavailable. Please try again shortly.", exception);
        }
    }

    private async Task<ApiResult<T>> ReadAsync<T>(HttpResponseMessage response, string path, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
        {
            return ApiResult<T>.Failure(await ProblemReader.ReadAsync(response, ct));
        }

        if (typeof(T) == typeof(bool) || response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.Accepted)
        {
            return ApiResult<T>.Success(typeof(T) == typeof(bool) ? (T)(object)true : default!);
        }

        try
        {
            T? value = await response.Content.ReadFromJsonAsync<T>(Json, ct);
            return value is null
                ? throw new ApiUnavailableException("The service returned an empty response.")
                : ApiResult<T>.Success(value);
        }
        catch (JsonException exception)
        {
            logger.LogWarning("API {Endpoint} returned an invalid response", path.Split('?')[0]);
            throw new ApiUnavailableException("The service returned an unexpected response.", exception);
        }
    }

    private static string Endpoint(HttpRequestMessage request) => request.RequestUri?.OriginalString.Split('?')[0] ?? "(unknown)";

    private static void AddFile(MultipartFormDataContent form, FileUpload file)
    {
        var content = new StreamContent(file.Content, 81920);
        content.Headers.ContentType = MediaTypeHeaderValue.TryParse(file.ContentType, out var type)
            ? type : new MediaTypeHeaderValue("application/octet-stream");
        form.Add(content, "File", file.FileName);
    }

    private static string Query(string path, Dictionary<string, string?> values) =>
        QueryHelpers.AddQueryString(path, values.Where(v => !string.IsNullOrWhiteSpace(v.Value))
            .Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)));
}
