using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SecurityPolicy.Api.Extensions;
using SecurityPolicy.Api.Security;
using SecurityPolicy.Application.Processing;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Processing;
using SecurityPolicy.Domain.Processing;

namespace SecurityPolicy.Api.Controllers;

/// <summary>
/// Administrator document-processing management and verification previews. Responses never contain storage
/// identifiers or file paths. Content endpoints are bounded (paged, at most 50 items; previews at most 20 000
/// characters) and additionally pass through the document access policy at Download level.
/// </summary>
[ApiController]
[Route("api/v1/processing")]
[Authorize(Policy = Policies.Administrator)]
[Produces("application/json")]
public sealed class ProcessingController(IProcessingService processing) : ControllerBase
{
    [HttpGet("summary")]
    public Task<ProcessingSummaryResponse> Summary(CancellationToken cancellationToken) => processing.GetSummaryAsync(cancellationToken);

    /// <summary>Document versions with their processing state. scope=current (default) or all; status=NotScheduled|Pending|…</summary>
    [HttpGet("versions")]
    public async Task<ActionResult<PagedResponse<ProcessingVersionRowResponse>>> List([FromQuery] string? search, [FromQuery] string? status,
        [FromQuery] string? fileType, [FromQuery] Guid? categoryId, [FromQuery] string? scope, [FromQuery] string? sort,
        [FromQuery] string? direction, [FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken cancellationToken) =>
        this.ToActionResult(await processing.ListAsync(
            new ProcessingQuery(search, status, fileType, categoryId, scope, sort, direction, page, pageSize), cancellationToken));

    [HttpGet("versions/{versionId:guid}")]
    public async Task<ActionResult<ProcessingVersionDetailsResponse>> Version(Guid versionId, CancellationToken cancellationToken) =>
        this.ToActionResult(await processing.GetVersionAsync(versionId, cancellationToken));

    [HttpGet("versions/{versionId:guid}/history")]
    public async Task<ActionResult<IReadOnlyList<ProcessingJobResponse>>> History(Guid versionId, CancellationToken cancellationToken)
    {
        var result = await processing.GetVersionAsync(versionId, cancellationToken);
        return result.Succeeded ? Ok(result.Value.History) : this.Problem(result.Error!);
    }

    [HttpGet("documents/{documentId:guid}")]
    public async Task<ActionResult<DocumentProcessingOverviewResponse>> Document(Guid documentId, CancellationToken cancellationToken) =>
        this.ToActionResult(await processing.GetDocumentAsync(documentId, cancellationToken));

    [HttpGet("jobs/{jobId:guid}")]
    public async Task<ActionResult<ProcessingJobResponse>> Job(Guid jobId, CancellationToken cancellationToken) =>
        this.ToActionResult(await processing.GetJobAsync(jobId, cancellationToken));

    /// <summary>Schedules a version that has never been processed.</summary>
    [EnableRateLimiting(RateLimitPolicies.Operations)]
    [HttpPost("versions/{versionId:guid}/schedule")]
    [ProducesResponseType<ProcessingJobResponse>(StatusCodes.Status202Accepted)]
    public Task<ActionResult<ProcessingJobResponse>> Schedule(Guid versionId, CancellationToken cancellationToken) =>
        RequestAsync(versionId, ProcessingTrigger.Schedule, cancellationToken);

    /// <summary>Creates a new job (next generation) after a failed or cancelled job.</summary>
    [EnableRateLimiting(RateLimitPolicies.Operations)]
    [HttpPost("versions/{versionId:guid}/retry")]
    [ProducesResponseType<ProcessingJobResponse>(StatusCodes.Status202Accepted)]
    public Task<ActionResult<ProcessingJobResponse>> Retry(Guid versionId, CancellationToken cancellationToken) =>
        RequestAsync(versionId, ProcessingTrigger.Retry, cancellationToken);

    /// <summary>Creates a new generation for a completed (or OCR-required) version; the current result stays active until it succeeds.</summary>
    [EnableRateLimiting(RateLimitPolicies.Operations)]
    [HttpPost("versions/{versionId:guid}/reprocess")]
    [ProducesResponseType<ProcessingJobResponse>(StatusCodes.Status202Accepted)]
    public Task<ActionResult<ProcessingJobResponse>> Reprocess(Guid versionId, CancellationToken cancellationToken) =>
        RequestAsync(versionId, ProcessingTrigger.Reprocess, cancellationToken);

    /// <summary>Cancels a pending job. Running jobs cannot be cancelled.</summary>
    [HttpPost("jobs/{jobId:guid}/cancel")]
    public async Task<ActionResult<ProcessingJobResponse>> Cancel(Guid jobId, CancellationToken cancellationToken) =>
        this.ToActionResult(await processing.CancelAsync(jobId, cancellationToken));

    [HttpGet("backfill")]
    public async Task<ActionResult<BackfillPreviewResponse>> BackfillPreview(CancellationToken cancellationToken) =>
        this.ToActionResult(await processing.GetBackfillPreviewAsync(cancellationToken));

    /// <summary>Schedules a bounded batch of existing, never-processed versions of active documents.</summary>
    [EnableRateLimiting(RateLimitPolicies.Operations)]
    [HttpPost("backfill")]
    public async Task<ActionResult<BackfillResponse>> Backfill(BackfillRequest request, CancellationToken cancellationToken) =>
        this.ToActionResult(await processing.BackfillAsync(request, cancellationToken));

    /// <summary>Bounded plain-text preview of the active (or requested) generation. Treat the text as untrusted.</summary>
    [HttpGet("versions/{versionId:guid}/preview")]
    public async Task<ActionResult<TextPreviewResponse>> Preview(Guid versionId, [FromQuery] int? generation, CancellationToken cancellationToken) =>
        this.ToActionResult(await processing.GetTextPreviewAsync(versionId, generation, cancellationToken));

    [HttpGet("versions/{versionId:guid}/blocks")]
    public async Task<ActionResult<ProcessingContentPageResponse<ContentBlockResponse>>> Blocks(Guid versionId, [FromQuery] int? generation,
        [FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken cancellationToken) =>
        this.ToActionResult(await processing.GetBlocksAsync(versionId, generation, page, pageSize, cancellationToken));

    [HttpGet("versions/{versionId:guid}/chunks")]
    public async Task<ActionResult<ProcessingContentPageResponse<ChunkResponse>>> Chunks(Guid versionId, [FromQuery] int? generation,
        [FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken cancellationToken) =>
        this.ToActionResult(await processing.GetChunksAsync(versionId, generation, page, pageSize, cancellationToken));

    private async Task<ActionResult<ProcessingJobResponse>> RequestAsync(Guid versionId, ProcessingTrigger trigger, CancellationToken cancellationToken)
    {
        var result = await processing.RequestAsync(versionId, trigger, cancellationToken);
        return result.Succeeded ? Accepted(result.Value) : this.Problem(result.Error!);
    }
}
