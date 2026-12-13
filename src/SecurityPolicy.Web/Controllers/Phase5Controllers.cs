using Microsoft.AspNetCore.Mvc;
using QRCoder;
using SecurityPolicy.Contracts.Auth;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Contracts.Notifications;
using SecurityPolicy.Contracts.Search;
using SecurityPolicy.Web.ApiClients;
using SecurityPolicy.Web.Security;
using SecurityPolicy.Web.ViewModels;
using SecurityPolicy.Web.Views;

namespace SecurityPolicy.Web.Controllers;

/// <summary>
/// Two-factor authentication for the signed-in user. Secrets (setup key, recovery codes) are rendered directly into
/// the response — never into TempData, logs or URLs — and such pages are marked no-store.
/// </summary>
public sealed class SecurityController(PortalApiClient api) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        ApiResult<MfaStatusResponse> status = await api.GetMfaStatusAsync(cancellationToken);
        return status.Succeeded ? View(new SecurityPageViewModel(status.Value!, new(), new(), new())) : NotFound();
    }

    [HttpPost]
    public async Task<IActionResult> BeginSetup([Bind(Prefix = "Setup")] MfaPasswordViewModel model, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
        {
            return await IndexWithErrorsAsync(cancellationToken);
        }

        ApiResult<MfaSetupResponse> result = await api.BeginMfaSetupAsync(model.CurrentPassword, cancellationToken);
        if (!result.Succeeded)
        {
            ModelState.AddApiProblem(result.Problem!, "Setup");
            return await IndexWithErrorsAsync(cancellationToken);
        }

        return RedirectToAction(nameof(Setup));
    }

    [HttpGet]
    public async Task<IActionResult> Setup(CancellationToken cancellationToken)
    {
        ApiResult<MfaSetupResponse> setup = await api.GetPendingMfaSetupAsync(cancellationToken);
        if (!setup.Succeeded)
        {
            this.Info("Start setting up two-factor authentication by confirming your password.");
            return RedirectToAction(nameof(Index));
        }

        return SetupView(setup.Value!, new MfaCodeViewModel());
    }

    [HttpPost]
    public async Task<IActionResult> Confirm([Bind(Prefix = "Confirm")] MfaCodeViewModel model, CancellationToken cancellationToken)
    {
        ApiResult<MfaSetupResponse> setup = await api.GetPendingMfaSetupAsync(cancellationToken);
        if (!setup.Succeeded)
        {
            this.Error("The setup expired. Start again.");
            return RedirectToAction(nameof(Index));
        }

        if (!ModelState.IsValid)
        {
            return SetupView(setup.Value!, new MfaCodeViewModel());
        }

        ApiResult<MfaRecoveryCodesResponse> result = await api.ConfirmMfaSetupAsync(model.Code.Trim(), cancellationToken);
        if (!result.Succeeded)
        {
            ModelState.AddApiProblem(result.Problem!, "Confirm");
            return SetupView(setup.Value!, new MfaCodeViewModel());
        }

        NoStore();
        return View("RecoveryCodes", new RecoveryCodesViewModel(result.Value!.RecoveryCodes, FirstSetup: true));
    }

    [HttpPost]
    public async Task<IActionResult> Disable([Bind(Prefix = "Disable")] MfaVerifyViewModel model, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
        {
            return await IndexWithErrorsAsync(cancellationToken);
        }

        ApiResult<bool> result = await api.DisableMfaAsync(new MfaVerifyRequest(model.CurrentPassword, model.Code.Trim()), cancellationToken);
        if (!result.Succeeded)
        {
            ModelState.AddApiProblem(result.Problem!, "Disable");
            return await IndexWithErrorsAsync(cancellationToken);
        }

        this.Success("Two-factor authentication is off. Your other sessions were signed out.");
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    public async Task<IActionResult> Regenerate([Bind(Prefix = "Regenerate")] MfaVerifyViewModel model, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
        {
            return await IndexWithErrorsAsync(cancellationToken);
        }

        ApiResult<MfaRecoveryCodesResponse> result = await api.RegenerateRecoveryCodesAsync(new MfaVerifyRequest(model.CurrentPassword, model.Code.Trim()), cancellationToken);
        if (!result.Succeeded)
        {
            ModelState.AddApiProblem(result.Problem!, "Regenerate");
            return await IndexWithErrorsAsync(cancellationToken);
        }

        NoStore();
        return View("RecoveryCodes", new RecoveryCodesViewModel(result.Value!.RecoveryCodes, FirstSetup: false));
    }

    private async Task<IActionResult> IndexWithErrorsAsync(CancellationToken cancellationToken)
    {
        ApiResult<MfaStatusResponse> status = await api.GetMfaStatusAsync(cancellationToken);
        return status.Succeeded ? View(nameof(Index), new SecurityPageViewModel(status.Value!, new(), new(), new())) : NotFound();
    }

    private ViewResult SetupView(MfaSetupResponse setup, MfaCodeViewModel confirm)
    {
        NoStore();
        return View(nameof(Setup), new MfaSetupPageViewModel(setup, QrCode(setup.AuthenticatorUri), confirm));
    }

    /// <summary>Rendered locally with QRCoder; the otpauth URI (which contains the key) never leaves this server.</summary>
    internal static string QrCode(string text)
    {
        using var generator = new QRCodeGenerator();
        using QRCodeData data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        byte[] png = new PngByteQRCode(data).GetGraphic(6);
        return "data:image/png;base64," + Convert.ToBase64String(png);
    }

    private void NoStore()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";
    }
}

/// <summary>Notification centre. Opening a notification re-checks access in the API (404 when no longer readable).</summary>
public sealed class NotificationsController(PortalApiClient api) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(bool unreadOnly, int page = 1, CancellationToken cancellationToken = default)
    {
        ApiResult<NotificationListResponse> list = await api.ListNotificationsAsync(unreadOnly, Math.Max(1, page), cancellationToken);
        return list.Succeeded ? View(new NotificationsPageViewModel(list.Value!, unreadOnly)) : View("~/Views/Shared/ServiceUnavailable.cshtml");
    }

    [HttpPost]
    public async Task<IActionResult> Open(Guid id, CancellationToken cancellationToken)
    {
        ApiResult<NotificationResponse> result = await api.OpenNotificationAsync(id, cancellationToken);
        if (!result.Succeeded)
        {
            this.Error("This notification is no longer available.");
            return RedirectToAction(nameof(Index));
        }

        NotificationResponse n = result.Value!;
        return n.Target switch
        {
            "Document" when n.DocumentId is { } documentId => RedirectToAction("Details", "Documents", new { area = "", id = documentId }),
            "Documents" => RedirectToAction("Index", "Documents", new { area = "" }),
            "Security" => RedirectToAction(nameof(SecurityController.Index), "Security", new { area = "" }),
            "Processing" when User.IsAdministrator() => RedirectToAction("Index", "Processing", new { area = "Admin" }),
            _ => RedirectToAction(nameof(Index))
        };
    }

    [HttpPost]
    public async Task<IActionResult> Mark(Guid id, bool read, bool unreadOnly, int page = 1, CancellationToken cancellationToken = default)
    {
        ApiResult<bool> result = await api.MarkNotificationAsync(id, read, cancellationToken);
        if (!result.Succeeded)
        {
            this.Error("This notification is no longer available.");
        }

        return RedirectToAction(nameof(Index), new { unreadOnly = unreadOnly ? true : (bool?)null, page });
    }

    [HttpPost]
    public async Task<IActionResult> ReadAll(CancellationToken cancellationToken)
    {
        await api.MarkAllNotificationsReadAsync(cancellationToken);
        this.Success("All notifications are marked as read.");
        return RedirectToAction(nameof(Index));
    }

    [HttpGet]
    public async Task<IActionResult> Preferences(CancellationToken cancellationToken)
    {
        ApiResult<NotificationPreferencesResponse> preferences = await api.GetNotificationPreferencesAsync(cancellationToken);
        return preferences.Succeeded ? View(new NotificationPreferencesPageViewModel(preferences.Value!)) : View("~/Views/Shared/ServiceUnavailable.cshtml");
    }

    [HttpPost]
    public async Task<IActionResult> Preferences(List<NotificationPreferenceInput> preferences, CancellationToken cancellationToken)
    {
        var request = new UpdateNotificationPreferencesRequest(preferences.Take(10)
            .Select(p => new NotificationPreferenceUpdate(p.Category, p.InApp, p.Email)).ToList());
        ApiResult<NotificationPreferencesResponse> result = await api.UpdateNotificationPreferencesAsync(request, cancellationToken);
        if (!result.Succeeded)
        {
            this.Error(result.Problem!.Title);
        }
        else
        {
            this.Success("Your notification preferences were saved.");
        }

        return RedirectToAction(nameof(Preferences));
    }
}

/// <summary>Saved documents. Bookmarks never grant access; the API hides documents the user can no longer read.</summary>
public sealed class BookmarksController(PortalApiClient api) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(int page = 1, CancellationToken cancellationToken = default)
    {
        ApiResult<PagedResponse<BookmarkResponse>> list = await api.ListBookmarksAsync(Math.Max(1, page), cancellationToken);
        return list.Succeeded ? View(new BookmarksPageViewModel(list.Value!)) : View("~/Views/Shared/ServiceUnavailable.cshtml");
    }

    [HttpPost]
    public async Task<IActionResult> Add(Guid id, CancellationToken cancellationToken)
    {
        ApiResult<bool> result = await api.AddBookmarkAsync(id, cancellationToken);
        if (!result.Succeeded)
        {
            return NotFound();
        }

        this.Success("The document was saved to your list.");
        return RedirectToAction("Details", "Documents", new { area = "", id });
    }

    [HttpPost]
    public async Task<IActionResult> Remove(Guid id, string? from, CancellationToken cancellationToken)
    {
        await api.RemoveBookmarkAsync(id, cancellationToken);
        this.Success("The document was removed from your saved documents.");
        return from == "list" ? RedirectToAction(nameof(Index)) : RedirectToAction("Details", "Documents", new { area = "", id });
    }
}

/// <summary>Side-by-side comparison of two versions of one document (Download access required, enforced by the API).</summary>
public sealed class CompareController(PortalApiClient api) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(Guid id, Guid? from, Guid? to, bool changesOnly, int page = 1, int? change = null,
        CancellationToken cancellationToken = default)
    {
        ApiResult<DocumentDetailsResponse> document = await api.GetDocumentAsync(id, cancellationToken);
        if (!document.Succeeded)
        {
            return NotFound();
        }

        return View(await BuildAsync(document.Value!, from, to, changesOnly, page, change, summarize: false, cancellationToken));
    }

    [HttpPost]
    public async Task<IActionResult> Summary(Guid id, Guid from, Guid to, CancellationToken cancellationToken)
    {
        ApiResult<DocumentDetailsResponse> document = await api.GetDocumentAsync(id, cancellationToken);
        if (!document.Succeeded)
        {
            return NotFound();
        }

        return View(nameof(Index), await BuildAsync(document.Value!, from, to, changesOnly: true, page: 1, change: null, summarize: true, cancellationToken));
    }

    private async Task<ComparisonPageViewModel> BuildAsync(DocumentDetailsResponse document, Guid? from, Guid? to, bool changesOnly, int page,
        int? change, bool summarize, CancellationToken cancellationToken)
    {
        List<DocumentVersionResponse> versions = [.. document.Versions.OrderBy(v => v.VersionNumber)];
        if (!document.CanDownload)
        {
            return new ComparisonPageViewModel(document, null, "Comparing versions needs permission to download this document.", null, null);
        }

        if (versions.Count < 2)
        {
            return new ComparisonPageViewModel(document, null, "This document has only one version, so there is nothing to compare.", null, null);
        }

        Guid target = to ?? (document.CurrentVersion?.Id ?? versions[^1].Id);
        int targetIndex = versions.FindIndex(v => v.Id == target);
        Guid source = from ?? versions[Math.Max(0, (targetIndex < 0 ? versions.Count - 1 : targetIndex) - 1)].Id;
        ApiResult<VersionComparisonResponse> comparison = await api.CompareVersionsAsync(document.Id, source, target, changesOnly, Math.Max(1, page), change, cancellationToken);
        if (!comparison.Succeeded)
        {
            return new ComparisonPageViewModel(document, null, comparison.Problem!.Status == 404 ? "These versions cannot be compared." : comparison.Problem.Title, null, null);
        }

        ChangeSummaryResponse? summary = null;
        string? summaryError = null;
        if (summarize)
        {
            ApiResult<ChangeSummaryResponse> result = await api.SummarizeChangesAsync(document.Id, source, target, cancellationToken);
            if (result.Succeeded)
            {
                summary = result.Value;
            }
            else
            {
                summaryError = result.Problem!.Status == 429 ? "Too many AI requests. Wait a minute and try again." : result.Problem.Title;
            }
        }

        return new ComparisonPageViewModel(document, comparison.Value, null, summary, summaryError);
    }
}

/// <summary>Advanced search. Results and counts come from the API and include only documents the user can read.</summary>
public sealed class SearchController(PortalApiClient api) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index([FromQuery] SearchFilter filter, CancellationToken cancellationToken)
    {
        ApiResult<IReadOnlyList<CategoryResponse>> categories = await api.ListCategoriesAsync(cancellationToken);
        IReadOnlyList<CategoryResponse> categoryList = categories.Succeeded ? categories.Value! : [];
        bool administrator = User.IsAdministrator();
        if (!filter.HasCriteria)
        {
            return View(new SearchPageViewModel(filter, null, categoryList, null, administrator));
        }

        if (!ModelState.IsValid)
        {
            return View(new SearchPageViewModel(filter, null, categoryList, "Shorten the search words (at most 300 characters).", administrator));
        }

        var criteria = new SearchCriteria(filter.Q?.Trim(), filter.Mode, filter.CategoryId, filter.Format, filter.Language,
            filter.UpdatedFrom is { } f ? new DateTimeOffset(f.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) : null,
            filter.UpdatedTo is { } t ? new DateTimeOffset(t.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero) : null,
            filter.Identifier?.Trim(), administrator ? filter.Status : null, administrator ? filter.Processing : null, filter.Sort, Math.Max(1, filter.Page));
        ApiResult<SearchResponse> results = await api.SearchAsync(criteria, cancellationToken);
        string? error = results.Succeeded ? null
            : results.Problem!.Status == 429 ? "Too many searches. Wait a minute and try again." : results.Problem.Title;
        return View(new SearchPageViewModel(filter, results.Value, categoryList, error, administrator));
    }
}
