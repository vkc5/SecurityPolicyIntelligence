using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SecurityPolicy.Api.Extensions;
using SecurityPolicy.Api.Security;
using SecurityPolicy.Application.Ai;
using SecurityPolicy.Application.Assistant;
using SecurityPolicy.Application.Indexing;
using SecurityPolicy.Contracts.Ai;
using SecurityPolicy.Contracts.Common;

namespace SecurityPolicy.Api.Controllers;

/// <summary>
/// Employee AI assistant. Every endpoint requires an authenticated session (global convention); conversations are
/// owner-only (others' ids return 404); answers are built only from documents the caller may read.
/// </summary>
[ApiController]
[Route("api/v1/assistant")]
[Produces("application/json")]
public sealed class AssistantController(IAssistantService assistant, IAiStatusService status) : ControllerBase
{
    [HttpGet("availability")]
    public Task<AiAvailabilityResponse> Availability(CancellationToken cancellationToken) => status.GetAvailabilityAsync(cancellationToken);

    [HttpGet("conversations")]
    public Task<IReadOnlyList<ConversationSummaryResponse>> List(CancellationToken cancellationToken) => assistant.ListAsync(cancellationToken);

    [HttpPost("conversations")]
    [ProducesResponseType<ConversationSummaryResponse>(StatusCodes.Status201Created)]
    public async Task<ActionResult<ConversationSummaryResponse>> Create(CreateConversationRequest request, CancellationToken cancellationToken)
    {
        var result = await assistant.CreateAsync(request, cancellationToken);
        return result.Succeeded ? CreatedAtAction(nameof(Get), new { id = result.Value.Id }, result.Value) : this.Problem(result.Error!);
    }

    [HttpGet("conversations/{id:guid}")]
    public async Task<ActionResult<ConversationResponse>> Get(Guid id, CancellationToken cancellationToken) =>
        this.ToActionResult(await assistant.GetAsync(id, cancellationToken));

    [HttpPut("conversations/{id:guid}")]
    public async Task<ActionResult<ConversationSummaryResponse>> Rename(Guid id, RenameConversationRequest request, CancellationToken cancellationToken) =>
        this.ToActionResult(await assistant.RenameAsync(id, request, cancellationToken));

    [HttpDelete("conversations/{id:guid}")]
    public async Task<ActionResult> Delete(Guid id, CancellationToken cancellationToken) =>
        this.ToNoContent(await assistant.DeleteAsync(id, cancellationToken));

    /// <summary>Asks a question. Rate limited per user; generation runs on the local AI runtime (non-streaming).</summary>
    [HttpPost("conversations/{id:guid}/messages")]
    [EnableRateLimiting(RateLimitPolicies.Assistant)]
    [RequestSizeLimit(64 * 1024)]
    public async Task<ActionResult<AskQuestionResponse>> Ask(Guid id, AskQuestionRequest request, CancellationToken cancellationToken) =>
        this.ToActionResult(await assistant.AskAsync(id, request, cancellationToken));

    [HttpPost("messages/{messageId:guid}/feedback")]
    public async Task<ActionResult> Feedback(Guid messageId, AnswerFeedbackRequest request, CancellationToken cancellationToken) =>
        this.ToNoContent(await assistant.FeedbackAsync(messageId, request, cancellationToken));

    /// <summary>Authorized preview of one cited source (exact stored text). 404 when not the caller's or no longer readable.</summary>
    [HttpGet("citations/{citationId:guid}")]
    public async Task<ActionResult<EvidencePreviewResponse>> Citation(Guid citationId, CancellationToken cancellationToken) =>
        this.ToActionResult(await assistant.GetEvidenceAsync(citationId, cancellationToken));
}

/// <summary>Administrator AI status, indexing management and retrieval diagnostics. Never returns credentials.</summary>
[ApiController]
[Route("api/v1/ai")]
[Authorize(Policy = Policies.Administrator)]
[Produces("application/json")]
public sealed class AiAdministrationController(IAiStatusService status, IIndexingService indexing) : ControllerBase
{
    [HttpGet("status")]
    public async Task<ActionResult<AiStatusResponse>> Status(CancellationToken cancellationToken) =>
        this.ToActionResult(await status.GetStatusAsync(cancellationToken));

    [HttpGet("indexing/summary")]
    public async Task<ActionResult<IndexingSummaryResponse>> Summary(CancellationToken cancellationToken) =>
        this.ToActionResult(await indexing.GetSummaryAsync(cancellationToken));

    [HttpGet("indexing/versions")]
    public async Task<ActionResult<PagedResponse<IndexingVersionResponse>>> Versions([FromQuery] string? state, [FromQuery] string? search,
        [FromQuery] int? page, CancellationToken cancellationToken) =>
        this.ToActionResult(await indexing.ListVersionsAsync(state, search, page, cancellationToken));

    [HttpGet("indexing/jobs")]
    public async Task<ActionResult<PagedResponse<IndexingJobResponse>>> Jobs([FromQuery] string? status, [FromQuery] int? page,
        CancellationToken cancellationToken) =>
        this.ToActionResult(await indexing.ListJobsAsync(status, page, cancellationToken));

    [EnableRateLimiting(RateLimitPolicies.Operations)]
    [HttpPost("indexing/versions/{versionId:guid}")]
    [ProducesResponseType<IndexingJobResponse>(StatusCodes.Status202Accepted)]
    public async Task<ActionResult<IndexingJobResponse>> Index(Guid versionId, CancellationToken cancellationToken)
    {
        var result = await indexing.RequestAsync(versionId, cancellationToken);
        return result.Succeeded ? Accepted(result.Value) : this.Problem(result.Error!);
    }

    [EnableRateLimiting(RateLimitPolicies.Operations)]
    [HttpPost("indexing/jobs/{jobId:guid}/retry")]
    [ProducesResponseType<IndexingJobResponse>(StatusCodes.Status202Accepted)]
    public async Task<ActionResult<IndexingJobResponse>> Retry(Guid jobId, CancellationToken cancellationToken)
    {
        var result = await indexing.RetryAsync(jobId, cancellationToken);
        return result.Succeeded ? Accepted(result.Value) : this.Problem(result.Error!);
    }

    [HttpPost("indexing/jobs/{jobId:guid}/cancel")]
    public async Task<ActionResult<IndexingJobResponse>> Cancel(Guid jobId, CancellationToken cancellationToken) =>
        this.ToActionResult(await indexing.CancelAsync(jobId, cancellationToken));

    [EnableRateLimiting(RateLimitPolicies.Operations)]
    [HttpPost("indexing/batch")]
    public async Task<ActionResult<IndexingBatchResponse>> Batch(IndexingBatchRequest request, CancellationToken cancellationToken) =>
        this.ToActionResult(await indexing.BatchAsync(request, cancellationToken));

    [HttpPost("retrieval/diagnostics")]
    [EnableRateLimiting(RateLimitPolicies.Assistant)]
    public async Task<ActionResult<RetrievalDiagnosticsResponse>> Diagnose(RetrievalDiagnosticsRequest request, CancellationToken cancellationToken) =>
        this.ToActionResult(await status.DiagnoseAsync(request, cancellationToken));
}

/// <summary>
/// Hybrid AI enhancement: runtime provider settings (Local / Hybrid), connection tests and external usage. Administrators
/// only (policy here, role re-checked by the service). The DeepSeek API key is never accepted or returned by any endpoint.
/// </summary>
[ApiController]
[Route("api/v1/ai/provider")]
[Authorize(Policy = Policies.Administrator)]
[Produces("application/json")]
public sealed class AiProviderController(IAiProviderSettingsService settings) : ControllerBase
{
    [HttpGet("settings")]
    public async Task<ActionResult<AiProviderSettingsResponse>> Get(CancellationToken cancellationToken) =>
        this.ToActionResult(await settings.GetAsync(cancellationToken));

    [HttpPut("settings")]
    [EnableRateLimiting(RateLimitPolicies.Operations)]
    public async Task<ActionResult<AiProviderSettingsResponse>> Update(UpdateAiProviderSettingsRequest request, CancellationToken cancellationToken) =>
        this.ToActionResult(await settings.UpdateAsync(request, cancellationToken));

    [HttpPost("test")]
    [EnableRateLimiting(RateLimitPolicies.Operations)]
    public async Task<ActionResult<AiConnectionTestResponse>> Test(AiConnectionTestRequest request, CancellationToken cancellationToken) =>
        this.ToActionResult(await settings.TestConnectionAsync(request, cancellationToken));

    [HttpGet("usage")]
    public async Task<ActionResult<AiUsageDashboardResponse>> Usage([FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to,
        CancellationToken cancellationToken) =>
        this.ToActionResult(await settings.GetUsageAsync(from, to, cancellationToken));
}
