using Microsoft.AspNetCore.Mvc;
using SecurityPolicy.Contracts.Processing;
using SecurityPolicy.Web.ApiClients;
using SecurityPolicy.Web.ViewModels;
using SecurityPolicy.Web.Security;

namespace SecurityPolicy.Web.Areas.Admin.Controllers;

/// <summary>
/// Administration → Document processing. All data comes from the API (which re-checks the Administrator role and
/// the document access policy); state-changing actions are POST-only and protected by the global antiforgery filter.
/// Extracted text is rendered with Razor HTML encoding only — never as trusted markup.
/// </summary>
public sealed class ProcessingController(PortalApiClient api) : AdminController
{
    public async Task<IActionResult> Index([FromQuery] ProcessingFilter filter, CancellationToken cancellationToken)
    {
        var summary = await api.GetProcessingSummaryAsync(cancellationToken);
        var versions = await api.ListProcessingAsync(filter.Search, filter.Status, filter.FileType, filter.CategoryId, filter.Scope,
            filter.Sort, filter.Direction, Math.Max(1, filter.Page), cancellationToken);
        var categories = await api.ListCategoriesAsync(cancellationToken);
        var backfill = await api.GetBackfillPreviewAsync(cancellationToken);
        if (!summary.Succeeded || !versions.Succeeded || !categories.Succeeded || !backfill.Succeeded)
        {
            return View("~/Views/Shared/ServiceUnavailable.cshtml");
        }

        return View(new ProcessingDashboardViewModel(summary.Value!, versions.Value!, categories.Value!, backfill.Value!, filter));
    }

    public async Task<IActionResult> Details(Guid id, CancellationToken cancellationToken)
    {
        var details = await api.GetProcessingVersionAsync(id, cancellationToken);
        return details.Succeeded ? View(details.Value) : NotFound();
    }

    public async Task<IActionResult> Content(Guid id, int? generation, int page = 1, CancellationToken cancellationToken = default)
    {
        var details = await api.GetProcessingVersionAsync(id, cancellationToken);
        if (!details.Succeeded)
        {
            return NotFound();
        }

        // Only the first page shows the bounded plain-text preview; every page shows its structured blocks.
        var preview = page <= 1 ? await api.GetTextPreviewAsync(id, generation, cancellationToken) : null;
        var blocks = await api.GetContentBlocksAsync(id, generation, Math.Max(1, page), cancellationToken);
        return View(new ProcessingContentViewModel(details.Value!, preview is { Succeeded: true } ? preview.Value : null,
            blocks.Succeeded ? blocks.Value : null, generation));
    }

    public async Task<IActionResult> Chunks(Guid id, int? generation, int page = 1, CancellationToken cancellationToken = default)
    {
        var details = await api.GetProcessingVersionAsync(id, cancellationToken);
        if (!details.Succeeded)
        {
            return NotFound();
        }

        var chunks = await api.GetChunksAsync(id, generation, Math.Max(1, page), cancellationToken);
        return View(new ProcessingChunksViewModel(details.Value!, chunks.Succeeded ? chunks.Value : null, generation));
    }

    [HttpPost]
    public Task<IActionResult> Schedule(Guid id, string? returnUrl, CancellationToken cancellationToken) =>
        RequestAsync(id, "schedule", "Processing was scheduled. The page updates when you refresh it.", returnUrl, cancellationToken);

    [HttpPost]
    public Task<IActionResult> Retry(Guid id, string? returnUrl, CancellationToken cancellationToken) =>
        RequestAsync(id, "retry", "A new processing attempt was queued.", returnUrl, cancellationToken);

    [HttpPost]
    public Task<IActionResult> Reprocess(Guid id, string? returnUrl, CancellationToken cancellationToken) =>
        RequestAsync(id, "reprocess", "Reprocessing was queued. The current result stays active until the new one is published.", returnUrl, cancellationToken);

    [HttpPost]
    public async Task<IActionResult> Cancel(Guid jobId, Guid id, string? returnUrl, CancellationToken cancellationToken)
    {
        var result = await api.CancelProcessingAsync(jobId, cancellationToken);
        if (result.Succeeded)
        {
            this.Success("The pending processing job was cancelled.");
        }
        else
        {
            this.Error(result.Problem!.Title);
        }

        return Back(returnUrl, id);
    }

    [HttpPost]
    public async Task<IActionResult> Backfill([Bind(Prefix = "Backfill")] BackfillFormViewModel form, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
        {
            this.Error("Choose a batch size between 1 and 500.");
            return RedirectToAction(nameof(Index));
        }

        var result = await api.BackfillAsync(new BackfillRequest(form.BatchSize, form.CurrentVersionsOnly, form.ReprocessOutdated), cancellationToken);
        if (!result.Succeeded)
        {
            this.Error(result.Problem!.Title);
        }
        else if (result.Value!.Scheduled == 0)
        {
            this.Info(form.ReprocessOutdated
                ? "No versions processed with an older pipeline were eligible. Nothing was scheduled."
                : "No unprocessed versions were eligible. Nothing was scheduled.");
        }
        else
        {
            this.Success(form.ReprocessOutdated
                ? $"{result.Value.Scheduled} version(s) scheduled for reprocessing with the current pipeline. {result.Value.RemainingEligible} outdated version(s) remain."
                : $"{result.Value.Scheduled} version(s) scheduled for processing. {result.Value.RemainingEligible} eligible version(s) remain.");
        }

        return RedirectToAction(nameof(Index));
    }

    private async Task<IActionResult> RequestAsync(Guid id, string action, string success, string? returnUrl, CancellationToken cancellationToken)
    {
        var result = await api.RequestProcessingAsync(id, action, cancellationToken);
        if (result.Succeeded)
        {
            this.Success(success);
        }
        else
        {
            this.Error(result.Problem!.Title);
        }

        return Back(returnUrl, id);
    }

    private IActionResult Back(string? returnUrl, Guid versionId) =>
        !string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)
            ? LocalRedirect(returnUrl)
            : RedirectToAction(nameof(Details), new { id = versionId });
}
