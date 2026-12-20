using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Evaluation;
using SecurityPolicy.Web.ApiClients;
using SecurityPolicy.Web.Security;
using SecurityPolicy.Web.ViewModels;
using SecurityPolicy.Web.Views;

namespace SecurityPolicy.Web.Areas.Admin.Controllers;

/// <summary>
/// Administration → AI evaluation: datasets, runs, human review, run comparison and aggregate assistant analytics.
/// The API re-checks the Administrator role for every call. Analytics never show questions, answers or who asked.
/// </summary>
public sealed class EvaluationController(PortalApiClient api) : AdminController
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<IActionResult> Index(int page = 1, CancellationToken cancellationToken = default)
    {
        var datasets = await api.ListEvaluationDatasetsAsync(cancellationToken);
        var runs = await api.ListEvaluationRunsAsync(Math.Max(1, page), cancellationToken);
        return datasets.Succeeded && runs.Succeeded
            ? View(new EvaluationHomeViewModel(datasets.Value!, runs.Value!))
            : View("~/Views/Shared/ServiceUnavailable.cshtml");
    }

    public async Task<IActionResult> Dataset(Guid id, CancellationToken cancellationToken)
    {
        var dataset = await api.GetEvaluationDatasetAsync(id, cancellationToken);
        return dataset.Succeeded ? View(dataset.Value!) : NotFound();
    }

    [HttpGet]
    public async Task<IActionResult> CreateDataset(Guid? derivedFromId, CancellationToken cancellationToken)
    {
        var datasets = await api.ListEvaluationDatasetsAsync(cancellationToken);
        var form = new CreateDatasetViewModel { DerivedFromId = derivedFromId };
        if (derivedFromId is { } parentId && datasets.Value?.FirstOrDefault(d => d.Id == parentId) is { } parent)
        {
            form.Name = parent.Name;
            form.Purpose = parent.Purpose;
            form.Description = parent.Description;
        }

        return View(new CreateDatasetPageViewModel(form, datasets.Value ?? []));
    }

    [HttpPost]
    public async Task<IActionResult> CreateDataset(CreateDatasetViewModel form, CancellationToken cancellationToken)
    {
        var datasets = await api.ListEvaluationDatasetsAsync(cancellationToken);
        IReadOnlyList<EvaluationDatasetSummaryResponse> list = datasets.Value ?? [];
        if (!ModelState.IsValid)
        {
            return View(new CreateDatasetPageViewModel(form, list));
        }

        List<EvaluationCaseInput>? cases;
        try
        {
            cases = JsonSerializer.Deserialize<List<EvaluationCaseInput>>(form.CasesJson, JsonOptions);
        }
        catch (JsonException)
        {
            cases = null;
        }

        if (cases is not { Count: > 0 })
        {
            ModelState.AddModelError(nameof(form.CasesJson), "The questions must be a JSON array in the format shown below.");
            return View(new CreateDatasetPageViewModel(form, list));
        }

        var result = await api.CreateEvaluationDatasetAsync(
            new CreateEvaluationDatasetRequest(form.Name.Trim(), form.Purpose, form.Description, cases, form.DerivedFromId), cancellationToken);
        if (!result.Succeeded)
        {
            ModelState.AddApiProblem(result.Problem!);
            return View(new CreateDatasetPageViewModel(form, list));
        }

        this.Success($"Dataset “{result.Value!.Summary.Name}” version {result.Value.Summary.Version} was created with {result.Value.Summary.CaseCount} questions.");
        return RedirectToAction(nameof(Dataset), new { id = result.Value.Summary.Id });
    }

    /// <summary>
    /// Start page for a run: choose the answer provider (without changing the global setting) and see the upper-bound cost.
    /// A paid (external) run is only queued after the administrator ticks the explicit cost confirmation.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> StartRun(Guid datasetId, string? label, string? provider, bool? thinking, CancellationToken cancellationToken)
    {
        var dataset = await api.GetEvaluationDatasetAsync(datasetId, cancellationToken);
        if (!dataset.Succeeded)
        {
            return NotFound();
        }

        string chosen = StartRunPageViewModel.Normalize(provider);
        var estimate = await api.EstimateEvaluationRunAsync(datasetId, chosen, thinking, cancellationToken);
        return View(new StartRunPageViewModel(dataset.Value!.Summary, chosen, thinking, label, estimate.Value,
            estimate.Succeeded ? null : estimate.Problem!.Title));
    }

    [HttpPost]
    [ActionName(nameof(StartRun))]
    public async Task<IActionResult> StartRunPost(Guid datasetId, string? label, string? provider, bool? thinking, bool confirmEstimatedCost,
        CancellationToken cancellationToken)
    {
        string chosen = StartRunPageViewModel.Normalize(provider);
        var request = new StartEvaluationRunRequest(datasetId, string.IsNullOrWhiteSpace(label) ? null : label.Trim(), chosen, thinking, confirmEstimatedCost);
        var result = await api.StartEvaluationRunAsync(request, cancellationToken);
        if (!result.Succeeded)
        {
            this.Error(result.Problem!.Title);
            return RedirectToAction(nameof(StartRun), new { datasetId, label, provider = chosen, thinking });
        }

        this.Success("The evaluation run was queued. It runs in the background, one question at a time; this page shows its progress.");
        return RedirectToAction(nameof(Run), new { id = result.Value!.Id });
    }

    public async Task<IActionResult> Run(Guid id, string? verdict, string? review, int page = 1, CancellationToken cancellationToken = default)
    {
        var run = await api.GetEvaluationRunAsync(id, cancellationToken);
        if (!run.Succeeded)
        {
            return NotFound();
        }

        var results = await api.ListEvaluationResultsAsync(id, verdict, review, Math.Max(1, page), cancellationToken);
        return results.Succeeded
            ? View(new RunPageViewModel(run.Value!, results.Value!, verdict, review))
            : View("~/Views/Shared/ServiceUnavailable.cshtml");
    }

    [HttpPost]
    public async Task<IActionResult> CancelRun(Guid id, CancellationToken cancellationToken)
    {
        var result = await api.CancelEvaluationRunAsync(id, cancellationToken);
        if (!result.Succeeded)
        {
            return Failed(result.Problem!, nameof(Run), new { id });
        }

        this.Success(result.Value!.Status == "Cancelled" ? "The run was cancelled." : "Cancellation requested: the run stops after the current question.");
        return RedirectToAction(nameof(Run), new { id });
    }

    [HttpPost]
    public async Task<IActionResult> Review(Guid id, Guid runId, string? humanVerdict, string? notes, int page = 1, CancellationToken cancellationToken = default)
    {
        var result = await api.ReviewEvaluationResultAsync(id, new ReviewEvaluationResultRequest(string.IsNullOrWhiteSpace(humanVerdict) ? null : humanVerdict,
            string.IsNullOrWhiteSpace(notes) ? null : notes.Trim()), cancellationToken);
        if (!result.Succeeded)
        {
            this.Error(result.Problem!.Title);
        }
        else
        {
            this.Success($"Review of question {result.Value!.Ordinal} saved.");
        }

        return Redirect(Url.Action(nameof(Run), new { id = runId, page }) + $"#result-{id:N}");
    }

    public async Task<IActionResult> ExportResults(Guid id, CancellationToken cancellationToken) =>
        await FileAsync(await api.ExportEvaluationResultsAsync(id, cancellationToken), nameof(Run), new { id });

    public async Task<IActionResult> Compare(Guid? baseline, Guid? candidate, CancellationToken cancellationToken)
    {
        var runs = await api.ListEvaluationRunsAsync(1, cancellationToken);
        if (!runs.Succeeded)
        {
            return View("~/Views/Shared/ServiceUnavailable.cshtml");
        }

        if (baseline is null || candidate is null)
        {
            return View(new CompareRunsPageViewModel(runs.Value!, baseline, candidate, null, null));
        }

        if (baseline == candidate)
        {
            return View(new CompareRunsPageViewModel(runs.Value!, baseline, candidate, null, "Choose two different runs."));
        }

        var comparison = await api.CompareEvaluationRunsAsync(baseline.Value, candidate.Value, cancellationToken);
        return View(new CompareRunsPageViewModel(runs.Value!, baseline, candidate, comparison.Value, comparison.Succeeded ? null : comparison.Problem!.Title));
    }

    public async Task<IActionResult> Analytics(DateOnly? from, DateOnly? to, CancellationToken cancellationToken)
    {
        var result = await api.GetAssistantAnalyticsAsync(Start(from), End(to), cancellationToken);
        return View(new AnalyticsPageViewModel(result.Value, from, to, result.Succeeded ? null : result.Problem!.Title));
    }

    public async Task<IActionResult> ExportAnalytics(DateOnly? from, DateOnly? to, CancellationToken cancellationToken) =>
        await FileAsync(await api.ExportAssistantAnalyticsAsync(Start(from), End(to), cancellationToken), nameof(Analytics), new { from, to });

    private static DateTimeOffset? Start(DateOnly? date) => date is { } d ? new DateTimeOffset(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) : null;

    private static DateTimeOffset? End(DateOnly? date) => date is { } d ? new DateTimeOffset(d.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero) : null;

    private Task<IActionResult> FileAsync(ApiResult<ApiDownload> download, string fallbackAction, object routeValues)
    {
        if (!download.Succeeded)
        {
            return Task.FromResult(Failed(download.Problem!, fallbackAction, routeValues));
        }

        HttpContext.Response.RegisterForDisposeAsync(download.Value!);
        Response.Headers.CacheControl = "no-store";
        return Task.FromResult<IActionResult>(File(download.Value!.Content, "text/csv; charset=utf-8", download.Value.FileName));
    }
}
