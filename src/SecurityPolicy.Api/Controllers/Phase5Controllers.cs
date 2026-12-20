using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SecurityPolicy.Api.Extensions;
using SecurityPolicy.Api.Security;
using SecurityPolicy.Application.Auth;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Application.Documents;
using SecurityPolicy.Application.Evaluation;
using SecurityPolicy.Application.Notifications;
using SecurityPolicy.Application.Search;
using SecurityPolicy.Contracts.Auth;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Contracts.Evaluation;
using SecurityPolicy.Contracts.Notifications;
using SecurityPolicy.Contracts.Search;

namespace SecurityPolicy.Api.Controllers;

/// <summary>Administrator reset of another user's two-factor authentication (lost device). Never returns secrets.</summary>
[ApiController]
[Route("api/v1/users/{id:guid}/mfa")]
[Authorize(Policy = Policies.Administrator)]
[Produces("application/json")]
[EnableRateLimiting(RateLimitPolicies.Mfa)]
public sealed class UserMfaController(IMfaService mfa) : ControllerBase
{
    [HttpPost("reset")]
    public async Task<IActionResult> Reset(Guid id, AdminMfaResetRequest request, CancellationToken cancellationToken) =>
        this.ToNoContent(await mfa.ResetByAdministratorAsync(this.RequiredUserId(), id, request, cancellationToken));
}

/// <summary>The caller's own notifications. Document notifications are re-authorized on every read.</summary>
[ApiController]
[Route("api/v1/notifications")]
[Produces("application/json")]
public sealed class NotificationsController(INotificationService notifications) : ControllerBase
{
    [HttpGet]
    public Task<NotificationListResponse> List([FromQuery] bool unreadOnly, [FromQuery] int? page, [FromQuery] int? pageSize,
        CancellationToken cancellationToken) => notifications.ListAsync(unreadOnly, page, pageSize, cancellationToken);

    [HttpGet("unread-count")]
    public async Task<UnreadCountResponse> UnreadCount(CancellationToken cancellationToken) =>
        new(await notifications.UnreadCountAsync(cancellationToken));

    /// <summary>Marks the notification read and returns it (404 when its document is no longer readable).</summary>
    [HttpPost("{id:guid}/open")]
    public async Task<ActionResult<NotificationResponse>> Open(Guid id, CancellationToken cancellationToken) =>
        this.ToActionResult(await notifications.OpenAsync(id, cancellationToken));

    [HttpPost("{id:guid}/read-state")]
    public async Task<IActionResult> Mark(Guid id, MarkNotificationRequest request, CancellationToken cancellationToken) =>
        this.ToNoContent(await notifications.MarkAsync(id, request.Read, cancellationToken));

    [HttpPost("read-all")]
    public async Task<UnreadCountResponse> ReadAll(CancellationToken cancellationToken)
    {
        await notifications.MarkAllReadAsync(cancellationToken);
        return new UnreadCountResponse(0);
    }

    [HttpGet("preferences")]
    public Task<NotificationPreferencesResponse> Preferences(CancellationToken cancellationToken) => notifications.GetPreferencesAsync(cancellationToken);

    [HttpPut("preferences")]
    public async Task<ActionResult<NotificationPreferencesResponse>> UpdatePreferences(UpdateNotificationPreferencesRequest request,
        CancellationToken cancellationToken) => this.ToActionResult(await notifications.UpdatePreferencesAsync(request, cancellationToken));
}

/// <summary>Personal bookmarks; they never grant access.</summary>
[ApiController]
[Produces("application/json")]
public sealed class BookmarksController(IBookmarkService bookmarks) : ControllerBase
{
    [HttpGet("api/v1/bookmarks")]
    public Task<PagedResponse<BookmarkResponse>> List([FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken cancellationToken) =>
        bookmarks.ListAsync(page, pageSize, cancellationToken);

    [HttpPut("api/v1/documents/{id:guid}/bookmark")]
    public async Task<IActionResult> Add(Guid id, CancellationToken cancellationToken) =>
        this.ToNoContent(await bookmarks.AddAsync(id, cancellationToken));

    [HttpDelete("api/v1/documents/{id:guid}/bookmark")]
    public async Task<IActionResult> Remove(Guid id, CancellationToken cancellationToken)
    {
        await bookmarks.RemoveAsync(id, cancellationToken);
        return NoContent();
    }
}

/// <summary>Version comparison (Download access to the document required) and the optional AI change summary.</summary>
[ApiController]
[Route("api/v1/documents/{id:guid}/compare")]
[Produces("application/json")]
public sealed class ComparisonController(IVersionComparisonService comparison) : ControllerBase
{
    [HttpGet]
    [EnableRateLimiting(RateLimitPolicies.Search)]
    public async Task<ActionResult<VersionComparisonResponse>> Compare(Guid id, [FromQuery] Guid from, [FromQuery] Guid to,
        [FromQuery] bool changesOnly, [FromQuery] int? page, [FromQuery] int? pageSize, [FromQuery] int? change, CancellationToken cancellationToken) =>
        this.ToActionResult(await comparison.CompareAsync(id, new ComparisonQuery(from, to, changesOnly, page, pageSize, change), cancellationToken));

    [HttpPost("summary")]
    [EnableRateLimiting(RateLimitPolicies.Assistant)]
    public async Task<ActionResult<ChangeSummaryResponse>> Summary(Guid id, [FromQuery] Guid from, [FromQuery] Guid to, CancellationToken cancellationToken) =>
        this.ToActionResult(await comparison.SummarizeAsync(id, from, to, cancellationToken));
}

/// <summary>Advanced document search; results and counts include only documents the caller can read.</summary>
[ApiController]
[Route("api/v1/search")]
[Produces("application/json")]
[EnableRateLimiting(RateLimitPolicies.Search)]
public sealed class SearchController(IDocumentSearchService search) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<SearchResponse>> Search([FromQuery] string? q, [FromQuery] string? mode, [FromQuery] Guid? categoryId,
        [FromQuery] string? format, [FromQuery] string? language, [FromQuery] DateTimeOffset? updatedFrom, [FromQuery] DateTimeOffset? updatedTo,
        [FromQuery] string? identifier, [FromQuery] string? status, [FromQuery] string? processing, [FromQuery] string? sort,
        [FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken cancellationToken) =>
        this.ToActionResult(await search.SearchAsync(new DocumentSearchQuery(q, mode, categoryId, format, language, updatedFrom, updatedTo,
            identifier, status, processing, sort, page, pageSize), cancellationToken));
}

/// <summary>Administrator AI evaluation: datasets, runs, results, human review, comparison and exports.</summary>
[ApiController]
[Route("api/v1/admin/evaluation")]
[Authorize(Policy = Policies.Administrator)]
[Produces("application/json")]
public sealed class EvaluationController(IEvaluationService evaluation, IAnalyticsService analytics) : ControllerBase
{
    [HttpGet("datasets")]
    public async Task<ActionResult<IReadOnlyList<EvaluationDatasetSummaryResponse>>> Datasets(CancellationToken cancellationToken) =>
        this.ToActionResult(await evaluation.ListDatasetsAsync(cancellationToken));

    [HttpGet("datasets/{id:guid}")]
    public async Task<ActionResult<EvaluationDatasetResponse>> Dataset(Guid id, CancellationToken cancellationToken) =>
        this.ToActionResult(await evaluation.GetDatasetAsync(id, cancellationToken));

    [HttpPost("datasets")]
    [EnableRateLimiting(RateLimitPolicies.Evaluation)]
    [LargeRequestBody(4 * 1024 * 1024)]
    public async Task<ActionResult<EvaluationDatasetResponse>> CreateDataset(CreateEvaluationDatasetRequest request, CancellationToken cancellationToken) =>
        this.ToActionResult(await evaluation.CreateDatasetAsync(request, cancellationToken));

    [HttpGet("runs")]
    public async Task<ActionResult<PagedResponse<EvaluationRunResponse>>> Runs([FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken cancellationToken) =>
        this.ToActionResult(await evaluation.ListRunsAsync(page, pageSize, cancellationToken));

    [HttpGet("runs/{id:guid}")]
    public async Task<ActionResult<EvaluationRunResponse>> Run(Guid id, CancellationToken cancellationToken) =>
        this.ToActionResult(await evaluation.GetRunAsync(id, cancellationToken));

    [HttpPost("runs")]
    [EnableRateLimiting(RateLimitPolicies.Evaluation)]
    public async Task<ActionResult<EvaluationRunResponse>> Start(StartEvaluationRunRequest request, CancellationToken cancellationToken) =>
        this.ToActionResult(await evaluation.StartRunAsync(request, cancellationToken));

    /// <summary>Hybrid AI: conservative cost estimate for a run (nothing is sent to any provider).</summary>
    [HttpGet("datasets/{id:guid}/estimate")]
    public async Task<ActionResult<EvaluationCostEstimateResponse>> Estimate(Guid id, [FromQuery] string? provider, [FromQuery] bool? thinking,
        CancellationToken cancellationToken) =>
        this.ToActionResult(await evaluation.EstimateRunAsync(id, provider, thinking, cancellationToken));

    [HttpPost("runs/{id:guid}/cancel")]
    public async Task<ActionResult<EvaluationRunResponse>> Cancel(Guid id, CancellationToken cancellationToken) =>
        this.ToActionResult(await evaluation.CancelRunAsync(id, cancellationToken));

    [HttpGet("runs/{id:guid}/results")]
    public async Task<ActionResult<PagedResponse<EvaluationResultResponse>>> Results(Guid id, [FromQuery] string? verdict, [FromQuery] string? review,
        [FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken cancellationToken) =>
        this.ToActionResult(await evaluation.ListResultsAsync(id, verdict, review, page, pageSize, cancellationToken));

    [HttpPut("results/{id:guid}/review")]
    public async Task<ActionResult<EvaluationResultResponse>> Review(Guid id, ReviewEvaluationResultRequest request, CancellationToken cancellationToken) =>
        this.ToActionResult(await evaluation.ReviewAsync(id, request, cancellationToken));

    [HttpGet("compare")]
    public async Task<ActionResult<EvaluationComparisonResponse>> Compare([FromQuery] Guid baseline, [FromQuery] Guid candidate, CancellationToken cancellationToken) =>
        this.ToActionResult(await evaluation.CompareAsync(baseline, candidate, cancellationToken));

    [HttpGet("runs/{id:guid}/results.csv")]
    [Produces("text/csv", "application/json")]
    public async Task<IActionResult> ExportResults(Guid id, CancellationToken cancellationToken) =>
        CsvFile(await evaluation.ExportResultsCsvAsync(id, cancellationToken), $"evaluation-run-{id:N}.csv");

    [HttpGet("analytics")]
    public async Task<ActionResult<AssistantAnalyticsResponse>> Analytics([FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to,
        CancellationToken cancellationToken) => this.ToActionResult(await analytics.GetAsync(from, to, cancellationToken));

    [HttpGet("analytics.csv")]
    [Produces("text/csv", "application/json")]
    public async Task<IActionResult> ExportAnalytics([FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to, CancellationToken cancellationToken) =>
        CsvFile(await analytics.ExportCsvAsync(from, to, cancellationToken), "assistant-analytics.csv");

    private IActionResult CsvFile(Result<string> result, string name)
    {
        if (!result.Succeeded)
        {
            return this.Problem(result.Error!);
        }

        // UTF-8 with BOM so spreadsheet programs detect the encoding (Arabic text included).
        byte[] bytes = [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(result.Value)];
        Response.Headers.CacheControl = "no-store";
        return File(bytes, "text/csv; charset=utf-8", name);
    }
}
