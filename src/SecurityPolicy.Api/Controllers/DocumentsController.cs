using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Net.Http.Headers;
using SecurityPolicy.Api.Extensions;
using SecurityPolicy.Api.Security;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Application.Documents;
using SecurityPolicy.Application.Processing;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Contracts.Processing;

namespace SecurityPolicy.Api.Controllers;

[ApiController]
[Route("api/v1/categories")]
[Produces("application/json")]
public sealed class CategoriesController(ICategoryService categories) : ControllerBase
{
    /// <summary>Administrators: all categories with totals. Others: only categories with readable documents.</summary>
    [HttpGet]
    public Task<IReadOnlyList<CategoryResponse>> List(CancellationToken cancellationToken) => categories.ListAsync(cancellationToken);

    [Authorize(Policy = Policies.Administrator)]
    [HttpGet("{id:guid}")]
    public async Task<ActionResult<CategoryResponse>> Get(Guid id, CancellationToken cancellationToken) =>
        this.ToActionResult(await categories.GetAsync(id, cancellationToken));

    [Authorize(Policy = Policies.Administrator)]
    [HttpPost]
    [ProducesResponseType<CategoryResponse>(StatusCodes.Status201Created)]
    public async Task<ActionResult<CategoryResponse>> Create(CategoryRequest request, CancellationToken cancellationToken)
    {
        var result = await categories.CreateAsync(request, cancellationToken);
        return result.Succeeded ? CreatedAtAction(nameof(Get), new { id = result.Value.Id }, result.Value) : this.Problem(result.Error!);
    }

    [Authorize(Policy = Policies.Administrator)]
    [HttpPut("{id:guid}")]
    public async Task<ActionResult<CategoryResponse>> Update(Guid id, CategoryRequest request, CancellationToken cancellationToken) =>
        this.ToActionResult(await categories.UpdateAsync(id, request, cancellationToken));

    /// <summary>What deleting the category would remove; allowed only when all its documents are archived.</summary>
    [Authorize(Policy = Policies.Administrator)]
    [HttpGet("{id:guid}/deletion-impact")]
    public async Task<ActionResult<CategoryDeletionImpactResponse>> DeletionImpact(Guid id, CancellationToken cancellationToken) =>
        this.ToActionResult(await categories.GetDeletionImpactAsync(id, cancellationToken));

    /// <summary>Deletes the category and permanently deletes its archived documents (typed name confirmation).</summary>
    [Authorize(Policy = Policies.Administrator)]
    [HttpPost("{id:guid}/delete")]
    public async Task<ActionResult<CategoryDeletedResponse>> Delete(Guid id, DeleteCategoryRequest request, CancellationToken cancellationToken) =>
        this.ToActionResult(await categories.DeleteAsync(id, request, cancellationToken));
}

public sealed class CreateDocumentForm
{
    [Required, StringLength(200)] public string Title { get; set; } = string.Empty;
    [StringLength(2000)] public string? Description { get; set; }
    [Required] public Guid CategoryId { get; set; }
    [Required, StringLength(20)] public string Classification { get; set; } = string.Empty;
    [StringLength(500)] public string? ChangeNote { get; set; }
    [Required] public IFormFile File { get; set; } = null!;

    /// <summary>The publication's own identifier, e.g. "NIST SP 800-61 Rev. 3" (optional).</summary>
    [StringLength(100)] public string? PublicationIdentifier { get; set; }

    /// <summary>Other names of the publication, one per line or separated by semicolons (optional, at most 10).</summary>
    [StringLength(1100)] public string? AlternativeIdentifiers { get; set; }
}

public sealed class UploadVersionForm
{
    [StringLength(500)] public string? ChangeNote { get; set; }
    [Required] public IFormFile File { get; set; } = null!;
}

/// <summary>
/// Document endpoints. Every read passes through the document access policy; inaccessible documents return
/// 404 so identifiers cannot be probed. Management operations require the Administrator role.
/// </summary>
[ApiController]
[Route("api/v1/documents")]
[Produces("application/json")]
public sealed class DocumentsController(IDocumentService documents, IProcessingService processing, IDocumentDeletionService deletion) : ControllerBase
{
    [HttpGet]
    public Task<PagedResponse<DocumentSummaryResponse>> List([FromQuery] string? search, [FromQuery] Guid? categoryId,
        [FromQuery] string? classification, [FromQuery] string? status, [FromQuery] string? sort,
        [FromQuery] string? direction, [FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken cancellationToken) =>
        documents.ListAsync(new DocumentQuery(search, categoryId, classification, status, sort, direction, page, pageSize), cancellationToken);

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<DocumentDetailsResponse>> Get(Guid id, CancellationToken cancellationToken) =>
        this.ToActionResult(await documents.GetAsync(id, cancellationToken));

    [HttpGet("{id:guid}/versions")]
    public async Task<ActionResult<IReadOnlyList<DocumentVersionResponse>>> Versions(Guid id, CancellationToken cancellationToken)
    {
        var result = await documents.GetAsync(id, cancellationToken);
        return result.Succeeded ? Ok(result.Value.Versions) : this.Problem(result.Error!);
    }

    /// <summary>Whether the current version has been prepared for search (no diagnostics; same visibility as the document).</summary>
    [HttpGet("{id:guid}/availability")]
    public async Task<ActionResult<DocumentAvailabilityResponse>> Availability(Guid id, CancellationToken cancellationToken) =>
        this.ToActionResult(await processing.GetAvailabilityAsync(id, cancellationToken));

    [HttpGet("{id:guid}/content")]
    [Produces("application/pdf", SupportedFileTypes.DocxContentType, "application/json")]
    public Task<IActionResult> DownloadCurrent(Guid id, CancellationToken cancellationToken) => DownloadAsync(id, null, cancellationToken);

    [HttpGet("{id:guid}/versions/{versionId:guid}/content")]
    [Produces("application/pdf", SupportedFileTypes.DocxContentType, "application/json")]
    public Task<IActionResult> DownloadVersion(Guid id, Guid versionId, CancellationToken cancellationToken) =>
        DownloadAsync(id, versionId, cancellationToken);

    [Authorize(Policy = Policies.Administrator)]
    [EnableRateLimiting(RateLimitPolicies.Operations)]
    [LargeRequestBody]
    [HttpPost]
    [Consumes("multipart/form-data")]
    [ProducesResponseType<DocumentDetailsResponse>(StatusCodes.Status201Created)]
    public async Task<ActionResult<DocumentDetailsResponse>> Create([FromForm] CreateDocumentForm form, CancellationToken cancellationToken)
    {
        await using Stream stream = form.File.OpenReadStream();
        var result = await documents.CreateAsync(new CreateDocumentCommand(form.Title, form.Description, form.CategoryId,
            form.Classification, form.ChangeNote, new DocumentUpload(stream, form.File.FileName, form.File.ContentType),
            form.PublicationIdentifier, DocumentValues.SplitIdentifiers(form.AlternativeIdentifiers)), cancellationToken);
        return result.Succeeded ? CreatedAtAction(nameof(Get), new { id = result.Value.Id }, result.Value) : this.Problem(result.Error!);
    }

    [Authorize(Policy = Policies.Administrator)]
    [HttpPut("{id:guid}")]
    public async Task<ActionResult<DocumentDetailsResponse>> Update(Guid id, UpdateDocumentRequest request, CancellationToken cancellationToken) =>
        this.ToActionResult(await documents.UpdateAsync(id, request, cancellationToken));

    [Authorize(Policy = Policies.Administrator)]
    [EnableRateLimiting(RateLimitPolicies.Operations)]
    [LargeRequestBody]
    [HttpPost("{id:guid}/versions")]
    [Consumes("multipart/form-data")]
    public async Task<ActionResult<DocumentDetailsResponse>> UploadVersion(Guid id, [FromForm] UploadVersionForm form, CancellationToken cancellationToken)
    {
        await using Stream stream = form.File.OpenReadStream();
        return this.ToActionResult(await documents.AddVersionAsync(id,
            new DocumentUpload(stream, form.File.FileName, form.File.ContentType), form.ChangeNote, cancellationToken));
    }

    [Authorize(Policy = Policies.Administrator)]
    [HttpPost("{id:guid}/archive")]
    public async Task<ActionResult<DocumentDetailsResponse>> Archive(Guid id, CancellationToken cancellationToken) =>
        this.ToActionResult(await documents.ArchiveAsync(id, cancellationToken));

    [Authorize(Policy = Policies.Administrator)]
    [HttpPost("{id:guid}/restore")]
    public async Task<ActionResult<DocumentDetailsResponse>> Restore(Guid id, CancellationToken cancellationToken) =>
        this.ToActionResult(await documents.RestoreAsync(id, cancellationToken));

    /// <summary>What a permanent deletion would remove; whether it is allowed now (archived, nothing in progress).</summary>
    [Authorize(Policy = Policies.Administrator)]
    [HttpGet("{id:guid}/deletion-impact")]
    public async Task<ActionResult<DocumentDeletionImpactResponse>> DeletionImpact(Guid id, CancellationToken cancellationToken) =>
        this.ToActionResult(await deletion.GetImpactAsync(id, cancellationToken));

    /// <summary>Permanently deletes an archived document and everything derived from it (typed title confirmation).</summary>
    [Authorize(Policy = Policies.Administrator)]
    [HttpPost("{id:guid}/delete")]
    public async Task<ActionResult<DocumentDeletedResponse>> Delete(Guid id, DeleteDocumentRequest request, CancellationToken cancellationToken) =>
        this.ToActionResult(await deletion.DeleteAsync(id, request, cancellationToken));

    [Authorize(Policy = Policies.Administrator)]
    [HttpGet("{id:guid}/permissions")]
    public async Task<ActionResult<DocumentPermissionsResponse>> Permissions(Guid id, CancellationToken cancellationToken) =>
        this.ToActionResult(await documents.GetPermissionsAsync(id, cancellationToken));

    [Authorize(Policy = Policies.Administrator)]
    [HttpPost("{id:guid}/permissions")]
    public async Task<ActionResult<DocumentPermissionsResponse>> Grant(Guid id, GrantPermissionRequest request, CancellationToken cancellationToken) =>
        this.ToActionResult(await documents.GrantAsync(id, request, cancellationToken));

    [Authorize(Policy = Policies.Administrator)]
    [HttpDelete("{id:guid}/permissions/{permissionId:guid}")]
    public async Task<ActionResult<DocumentPermissionsResponse>> Revoke(Guid id, Guid permissionId, CancellationToken cancellationToken) =>
        this.ToActionResult(await documents.RevokeAsync(id, permissionId, cancellationToken));

    private async Task<IActionResult> DownloadAsync(Guid id, Guid? versionId, CancellationToken cancellationToken)
    {
        Result<DocumentDownload> result = await documents.OpenDownloadAsync(id, versionId, cancellationToken);
        if (!result.Succeeded)
        {
            return this.Problem(result.Error!);
        }

        DocumentDownload file = result.Value;
        Response.Headers["X-Content-SHA256"] = file.Sha256;
        Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
        // FileStreamResult writes an RFC 6266 Content-Disposition with an encoded filename* parameter.
        return new FileStreamResult(file.Content, new MediaTypeHeaderValue(file.ContentType))
        {
            FileDownloadName = file.FileName,
            EnableRangeProcessing = false
        };
    }
}
