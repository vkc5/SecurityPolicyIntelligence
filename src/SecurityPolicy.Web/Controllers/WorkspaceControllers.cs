using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using SecurityPolicy.Contracts.Administration;
using SecurityPolicy.Contracts.Auth;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Web.ApiClients;
using SecurityPolicy.Web.Security;
using SecurityPolicy.Web.ViewModels;
using SecurityPolicy.Web.Views;

namespace SecurityPolicy.Web.Controllers;

public sealed class DashboardController(PortalApiClient api) : Controller
{
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        ApiResult<EmployeeDashboardResponse> mine = await api.GetEmployeeDashboardAsync(cancellationToken);
        if (!mine.Succeeded)
        {
            return View("~/Views/Shared/ServiceUnavailable.cshtml");
        }

        if (User.IsAdministrator())
        {
            ApiResult<AdminDashboardResponse> stats = await api.GetAdminDashboardAsync(cancellationToken);
            if (stats.Succeeded)
            {
                return View("Administrator", new AdminDashboardViewModel(stats.Value!, mine.Value!));
            }
        }

        return View("Employee", mine.Value);
    }
}

public sealed class ProfileController(PortalApiClient api) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        ApiResult<ProfileResponse> profile = await api.GetProfileAsync(cancellationToken);
        return profile.Succeeded
            ? View(new ProfilePageViewModel(profile.Value!, new EditProfileViewModel { FirstName = profile.Value!.FirstName, LastName = profile.Value.LastName }))
            : NotFound();
    }

    [HttpPost]
    public async Task<IActionResult> Index([Bind(Prefix = "Edit")] EditProfileViewModel edit, CancellationToken cancellationToken)
    {
        ApiResult<ProfileResponse> current = await api.GetProfileAsync(cancellationToken);
        if (!current.Succeeded)
        {
            return NotFound();
        }

        if (!ModelState.IsValid)
        {
            return View(new ProfilePageViewModel(current.Value!, edit));
        }

        ApiResult<ProfileResponse> updated = await api.UpdateProfileAsync(new UpdateProfileRequest(edit.FirstName, edit.LastName), cancellationToken);
        if (!updated.Succeeded)
        {
            ModelState.AddApiProblem(updated.Problem!, "Edit");
            return View(new ProfilePageViewModel(current.Value!, edit));
        }

        await RefreshPrincipalAsync(cancellationToken);
        this.Success("Your profile has been updated.");
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    public async Task<IActionResult> SendVerification(CancellationToken cancellationToken)
    {
        ApiResult<EmailDispatchResponse> result = await api.SendEmailVerificationAsync(cancellationToken);
        if (result.Succeeded)
        {
            this.EmailOutcome(result.Value!, "Verification email:");
        }
        else
        {
            this.Error(result.Problem!.Title);
        }

        return RedirectToAction(nameof(Index));
    }

    [HttpGet]
    public async Task<IActionResult> ChangePassword(CancellationToken cancellationToken) =>
        View(new ChangePasswordViewModel { Policy = (await api.GetPasswordPolicyAsync(cancellationToken)).Value });

    [HttpPost]
    public async Task<IActionResult> ChangePassword(ChangePasswordViewModel model, CancellationToken cancellationToken)
    {
        model.Policy = (await api.GetPasswordPolicyAsync(cancellationToken)).Value;
        if (!ModelState.IsValid)
        {
            return View(Clear(model));
        }

        ApiResult<ChangePasswordResponse> result = await api.ChangePasswordAsync(
            new ChangePasswordRequest(model.CurrentPassword, model.NewPassword), cancellationToken);
        if (!result.Succeeded)
        {
            ModelState.AddApiProblem(result.Problem!);
            return View(Clear(model));
        }

        // Every API session (including the old one) was revoked; continue with the fresh session token.
        ApiResult<CurrentUserResponse> session = await api.GetSessionAsync(result.Value!.SessionToken, cancellationToken);
        if (session.Succeeded)
        {
            await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, PrincipalFactory.Create(session.Value!),
                PrincipalFactory.Properties(result.Value.SessionToken, result.Value.ExpiresAtUtc));
        }

        this.Success("Your password has been changed. All other sessions were signed out.");
        return RedirectToAction(nameof(Index));
    }

    private async Task RefreshPrincipalAsync(CancellationToken cancellationToken)
    {
        AuthenticateResult auth = await HttpContext.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        string? token = auth.Properties?.GetTokenValue(SessionTokens.ApiSession);
        if (token is null || auth.Properties is null)
        {
            return;
        }

        ApiResult<CurrentUserResponse> session = await api.GetSessionAsync(token, cancellationToken);
        if (session.Succeeded)
        {
            await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, PrincipalFactory.Create(session.Value!), auth.Properties);
        }
    }

    private static ChangePasswordViewModel Clear(ChangePasswordViewModel model)
    {
        model.CurrentPassword = string.Empty;
        model.NewPassword = string.Empty;
        model.ConfirmPassword = string.Empty;
        return model;
    }
}

/// <summary>Employee-facing library. Every list, detail and download is authorized by the API.</summary>
public sealed class DocumentsController(PortalApiClient api) : Controller
{
    public async Task<IActionResult> Index([FromQuery] DocumentFilter filter, CancellationToken cancellationToken)
    {
        filter.Status = null;
        ApiResult<PagedResponse<DocumentSummaryResponse>> documents = await api.ListDocumentsAsync(filter.Search, filter.CategoryId,
            filter.Classification, "Active", filter.Sort, filter.Direction, Math.Max(1, filter.Page), cancellationToken);
        ApiResult<IReadOnlyList<CategoryResponse>> categories = await api.ListCategoriesAsync(cancellationToken);
        if (!documents.Succeeded || !categories.Succeeded)
        {
            return View("~/Views/Shared/ServiceUnavailable.cshtml");
        }

        return View(new DocumentListViewModel(documents.Value!, categories.Value!, filter, ManagementView: false));
    }

    public async Task<IActionResult> Details(Guid id, CancellationToken cancellationToken)
    {
        ApiResult<DocumentDetailsResponse> document = await api.GetDocumentAsync(id, cancellationToken);
        if (!document.Succeeded)
        {
            return NotFound();
        }

        // Employee-safe availability only (no diagnostics); omitted if it cannot be loaded.
        var availability = await api.GetDocumentAvailabilityAsync(id, cancellationToken);
        ViewData["Availability"] = availability.Succeeded ? availability.Value : null;
        return View(document.Value);
    }

    /// <summary>Streams the authorized file from the API to the browser without buffering it.</summary>
    public async Task<IActionResult> Download(Guid id, Guid? versionId, CancellationToken cancellationToken)
    {
        ApiResult<ApiDownload> download = await api.DownloadAsync(id, versionId, cancellationToken);
        if (!download.Succeeded)
        {
            if (download.Problem!.Status == StatusCodes.Status403Forbidden)
            {
                this.Error(download.Problem.Title);
                return RedirectToAction(nameof(Details), new { id });
            }

            if (download.Problem.Status == StatusCodes.Status404NotFound)
            {
                return NotFound();
            }

            this.Error(download.Problem.Title);
            return RedirectToAction(nameof(Details), new { id });
        }

        HttpContext.Response.RegisterForDisposeAsync(download.Value!);
        Response.Headers.CacheControl = "no-store";
        return File(download.Value!.Content, download.Value.ContentType, download.Value.FileName);
    }
}
