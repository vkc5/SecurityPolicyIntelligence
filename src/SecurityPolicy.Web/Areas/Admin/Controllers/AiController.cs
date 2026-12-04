using Microsoft.AspNetCore.Mvc;
using SecurityPolicy.Web.ApiClients;
using SecurityPolicy.Web.Security;
using SecurityPolicy.Web.ViewModels;

namespace SecurityPolicy.Web.Areas.Admin.Controllers;

/// <summary>
/// Administration → AI and indexing, and Retrieval diagnostics. The API re-checks the Administrator role for every call;
/// actions are POST-only (global antiforgery). No endpoint, credential or document text beyond diagnostics excerpts is shown.
/// </summary>
public sealed class AiController(PortalApiClient api) : AdminController
{
    public async Task<IActionResult> Index(string? state, string? search, int page = 1, string? jobStatus = null, int jobPage = 1,
        CancellationToken cancellationToken = default)
    {
        var status = await api.GetAiStatusAsync(cancellationToken);
        var summary = await api.GetIndexingSummaryAsync(cancellationToken);
        var versions = await api.ListIndexingVersionsAsync(state, search, Math.Max(1, page), cancellationToken);
        var jobs = await api.ListIndexingJobsAsync(jobStatus, Math.Max(1, jobPage), cancellationToken);
        if (!status.Succeeded || !summary.Succeeded || !versions.Succeeded || !jobs.Succeeded)
        {
            return View("~/Views/Shared/ServiceUnavailable.cshtml");
        }

        return View(new AiAdminViewModel(status.Value!, summary.Value!, versions.Value!, jobs.Value!, state, search, jobStatus));
    }

    [HttpPost]
    public async Task<IActionResult> IndexVersion(Guid versionId, string? returnUrl, CancellationToken cancellationToken)
    {
        var result = await api.RequestIndexingAsync(versionId, cancellationToken);
        Report(result.Succeeded, result.Problem?.Title, "Indexing was queued. Refresh the page to follow its progress.");
        return Back(returnUrl);
    }

    [HttpPost]
    public async Task<IActionResult> Retry(Guid jobId, string? returnUrl, CancellationToken cancellationToken)
    {
        var result = await api.RetryIndexingAsync(jobId, cancellationToken);
        Report(result.Succeeded, result.Problem?.Title, "A new indexing attempt was queued.");
        return Back(returnUrl);
    }

    [HttpPost]
    public async Task<IActionResult> Cancel(Guid jobId, string? returnUrl, CancellationToken cancellationToken)
    {
        var result = await api.CancelIndexingAsync(jobId, cancellationToken);
        Report(result.Succeeded, result.Problem?.Title, "The indexing job was cancelled. Vectors already written are kept and reused by a retry.");
        return Back(returnUrl);
    }

    [HttpPost]
    public async Task<IActionResult> Batch(int batchSize, string mode, CancellationToken cancellationToken)
    {
        var result = await api.IndexBatchAsync(batchSize, mode, cancellationToken);
        if (!result.Succeeded)
        {
            this.Error(result.Problem!.Title);
        }
        else if (result.Value!.Scheduled == 0)
        {
            this.Info("No eligible versions were found. Nothing was scheduled.");
        }
        else
        {
            this.Success($"{result.Value.Scheduled} version(s) queued for indexing. {result.Value.RemainingEligible} eligible version(s) remain.");
        }

        return RedirectToAction(nameof(Index));
    }

    [HttpGet]
    public IActionResult Diagnostics() => View(new DiagnosticsViewModel(new DiagnosticsFormModel(), null));

    [HttpPost]
    public async Task<IActionResult> Diagnostics([Bind(Prefix = "Form")] DiagnosticsFormModel form, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
        {
            return View(new DiagnosticsViewModel(form, null));
        }

        var result = await api.DiagnoseRetrievalAsync(form.Question, form.UseQueryUnderstanding, cancellationToken);
        if (!result.Succeeded)
        {
            this.Error(result.Problem!.Title);
            return View(new DiagnosticsViewModel(form, null));
        }

        return View(new DiagnosticsViewModel(form, result.Value));
    }

    private void Report(bool succeeded, string? problem, string success)
    {
        if (succeeded)
        {
            this.Success(success);
        }
        else
        {
            this.Error(problem ?? "The request failed.");
        }
    }

    private IActionResult Back(string? returnUrl) =>
        !string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl) ? LocalRedirect(returnUrl) : RedirectToAction(nameof(Index));
}
