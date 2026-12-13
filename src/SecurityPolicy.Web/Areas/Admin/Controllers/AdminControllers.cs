using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SecurityPolicy.Contracts.Administration;
using SecurityPolicy.Contracts.Auth;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Contracts.Users;
using SecurityPolicy.Web.ApiClients;
using SecurityPolicy.Web.Security;
using SecurityPolicy.Web.ViewModels;
using SecurityPolicy.Web.Views;

namespace SecurityPolicy.Web.Areas.Admin.Controllers;

/// <summary>
/// Administrator pages. The [Authorize] policy only controls page access in MVC; the API independently
/// enforces the Administrator role on every operation these pages call.
/// </summary>
[Area("Admin")]
[Authorize(Policy = WebRoles.Administrator)]
public abstract class AdminController : Controller
{
    protected Guid CurrentUserId => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out Guid id) ? id : Guid.Empty;

    protected IActionResult Failed(ApiProblem problem, string redirectAction, object? routeValues = null)
    {
        this.Error(problem.Title);
        return RedirectToAction(redirectAction, routeValues);
    }
}

public sealed class UsersController(PortalApiClient api) : AdminController
{
    public async Task<IActionResult> Index([FromQuery] UserFilter filter, CancellationToken cancellationToken)
    {
        var users = await api.ListUsersAsync(filter.Search, filter.Role, filter.Status, filter.Sort, filter.Direction, Math.Max(1, filter.Page), cancellationToken);
        return users.Succeeded ? View(new UserListViewModel(users.Value!, filter, CurrentUserId)) : View("~/Views/Shared/ServiceUnavailable.cshtml");
    }

    [HttpGet]
    public IActionResult Create() => View(new CreateUserViewModel());

    [HttpPost]
    public async Task<IActionResult> Create(CreateUserViewModel model, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
        {
            return View(model);
        }

        ApiResult<CreateUserResponse> created = await api.CreateUserAsync(
            new CreateUserRequest(model.Email.Trim(), model.FirstName, model.LastName, model.Role), cancellationToken);
        if (!created.Succeeded)
        {
            ModelState.AddApiProblem(created.Problem!);
            return View(model);
        }

        this.EmailOutcome(created.Value!.Invitation, $"Account created for {created.Value.User.Email} (pending activation).");
        return RedirectToAction(nameof(Details), new { id = created.Value.User.Id });
    }

    public async Task<IActionResult> Details(Guid id, CancellationToken cancellationToken)
    {
        ApiResult<UserDetailsResponse> user = await api.GetUserAsync(id, cancellationToken);
        return user.Succeeded ? View(new UserDetailsViewModel(user.Value!, id == CurrentUserId)) : NotFound();
    }

    [HttpGet]
    public async Task<IActionResult> Edit(Guid id, CancellationToken cancellationToken)
    {
        ApiResult<UserDetailsResponse> user = await api.GetUserAsync(id, cancellationToken);
        if (!user.Succeeded)
        {
            return NotFound();
        }

        var u = user.Value!;
        return View(new EditUserViewModel { Id = u.Id, Email = u.Email, FirstName = u.FirstName, LastName = u.LastName, Role = u.Role, OriginalRole = u.Role, IsSelf = id == CurrentUserId });
    }

    [HttpPost]
    public async Task<IActionResult> Edit(Guid id, EditUserViewModel model, CancellationToken cancellationToken)
    {
        model.Id = id;
        model.IsSelf = id == CurrentUserId;
        if (!ModelState.IsValid)
        {
            return View(model);
        }

        ApiResult<UserDetailsResponse> updated = await api.UpdateUserAsync(id, new UpdateUserRequest(model.FirstName, model.LastName), cancellationToken);
        if (!updated.Succeeded)
        {
            ModelState.AddApiProblem(updated.Problem!);
            return View(model);
        }

        if (!model.IsSelf && !string.Equals(model.Role, model.OriginalRole, StringComparison.Ordinal))
        {
            ApiResult<UserDetailsResponse> role = await api.ChangeRoleAsync(id, model.Role, cancellationToken);
            if (!role.Succeeded)
            {
                ModelState.AddApiProblem(role.Problem!);
                model.Role = model.OriginalRole;
                return View(model);
            }

            this.Success($"Details saved. Role changed to {model.Role}; the user's existing sessions were signed out.");
        }
        else
        {
            this.Success("User details saved.");
        }

        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    public async Task<IActionResult> Activate(Guid id, CancellationToken cancellationToken)
    {
        var result = await api.ActivateUserAsync(id, cancellationToken);
        if (!result.Succeeded) { return Failed(result.Problem!, nameof(Details), new { id }); }
        this.Success("The account is active again. A notification email was queued.");
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    public async Task<IActionResult> Deactivate(Guid id, CancellationToken cancellationToken)
    {
        var result = await api.DeactivateUserAsync(id, cancellationToken);
        if (!result.Succeeded) { return Failed(result.Problem!, nameof(Details), new { id }); }
        this.Success("The account was deactivated and all of its sessions were revoked.");
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    public async Task<IActionResult> ResendInvitation(Guid id, CancellationToken cancellationToken)
    {
        var result = await api.ResendInvitationAsync(id, cancellationToken);
        if (!result.Succeeded) { return Failed(result.Problem!, nameof(Details), new { id }); }
        this.EmailOutcome(result.Value!, "Invitation: previous invitation links were invalidated.");
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    public async Task<IActionResult> SendPasswordReset(Guid id, CancellationToken cancellationToken)
    {
        var result = await api.SendPasswordResetAsync(id, cancellationToken);
        if (!result.Succeeded) { return Failed(result.Problem!, nameof(Details), new { id }); }
        this.EmailOutcome(result.Value!, "Password reset:");
        return RedirectToAction(nameof(Details), new { id });
    }

    /// <summary>Phase 5: administrator reset of a user's two-factor authentication (re-authentication with the administrator's password).</summary>
    [HttpPost]
    public async Task<IActionResult> ResetMfa(Guid id, AdminMfaResetViewModel model, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
        {
            this.Error("Enter your own password to confirm the reset.");
            return RedirectToAction(nameof(Details), new { id });
        }

        var result = await api.ResetUserMfaAsync(id, new AdminMfaResetRequest(model.AdministratorPassword, model.Reason), cancellationToken);
        if (!result.Succeeded) { return Failed(result.Problem!, nameof(Details), new { id }); }
        this.Success("Two-factor authentication was reset. The user was signed out everywhere and notified.");
        return RedirectToAction(nameof(Details), new { id });
    }
}

public sealed class DocumentsController(PortalApiClient api) : AdminController
{
    public async Task<IActionResult> Index([FromQuery] DocumentFilter filter, CancellationToken cancellationToken)
    {
        var documents = await api.ListDocumentsAsync(filter.Search, filter.CategoryId, filter.Classification, filter.Status,
            filter.Sort, filter.Direction, Math.Max(1, filter.Page), cancellationToken);
        var categories = await api.ListCategoriesAsync(cancellationToken);
        if (!documents.Succeeded || !categories.Succeeded)
        {
            return View("~/Views/Shared/ServiceUnavailable.cshtml");
        }

        return View(new DocumentListViewModel(documents.Value!, categories.Value!, filter, ManagementView: true));
    }

    [HttpGet]
    public async Task<IActionResult> Create(CancellationToken cancellationToken) =>
        View(new DocumentFormViewModel { Categories = await CategoriesAsync(cancellationToken) });

    [HttpPost]
    [RequestSizeLimit(Program.MaxUploadRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = Program.MaxUploadRequestBytes)]
    public async Task<IActionResult> Create(DocumentFormViewModel model, CancellationToken cancellationToken)
    {
        model.Categories = await CategoriesAsync(cancellationToken);
        if (model.File is null || model.File.Length == 0)
        {
            ModelState.AddModelError(nameof(model.File), "Choose a PDF or DOCX file to upload.");
        }

        if (!ModelState.IsValid)
        {
            return View(model);
        }

        await using Stream stream = model.File!.OpenReadStream();
        var created = await api.CreateDocumentAsync(model.Title, model.Description, model.CategoryId!.Value, model.Classification,
            model.ChangeNote, new FileUpload(stream, model.File.FileName, model.File.ContentType), cancellationToken,
            model.PublicationIdentifier, model.AlternativeIdentifiers);
        if (!created.Succeeded)
        {
            ModelState.AddApiProblem(created.Problem!);
            return View(model);
        }

        this.Success($"“{created.Value!.Title}” was uploaded as version 1.");
        return RedirectToAction(nameof(Details), new { id = created.Value.Id });
    }

    public async Task<IActionResult> Details(Guid id, CancellationToken cancellationToken)
    {
        var document = await api.GetDocumentAsync(id, cancellationToken);
        if (!document.Succeeded)
        {
            return NotFound();
        }

        // Processing status is supplementary: the page still renders if it cannot be loaded.
        var processing = await api.GetDocumentProcessingAsync(id, cancellationToken);
        return View(new VersionsViewModel(document.Value!, new VersionUploadViewModel(), processing.Succeeded ? processing.Value : null));
    }

    [HttpGet]
    public async Task<IActionResult> Edit(Guid id, CancellationToken cancellationToken)
    {
        var document = await api.GetDocumentAsync(id, cancellationToken);
        if (!document.Succeeded)
        {
            return NotFound();
        }

        var d = document.Value!;
        return View(new DocumentFormViewModel
        {
            Id = d.Id,
            Title = d.Title,
            Description = d.Description,
            CategoryId = d.CategoryId,
            Classification = d.Classification,
            PublicationIdentifier = d.PublicationIdentifier,
            AlternativeIdentifiers = string.Join("\n", d.AlternativeIdentifiers ?? []),
            Categories = await CategoriesAsync(cancellationToken)
        });
    }

    [HttpPost]
    public async Task<IActionResult> Edit(Guid id, DocumentFormViewModel model, CancellationToken cancellationToken)
    {
        model.Id = id;
        model.Categories = await CategoriesAsync(cancellationToken);
        ModelState.Remove(nameof(model.File));
        if (!ModelState.IsValid)
        {
            return View(model);
        }

        var updated = await api.UpdateDocumentAsync(id, new UpdateDocumentRequest(model.Title, model.Description, model.CategoryId!.Value, model.Classification,
            model.PublicationIdentifier, DocumentValues.SplitIdentifiers(model.AlternativeIdentifiers)), cancellationToken);
        if (!updated.Succeeded)
        {
            ModelState.AddApiProblem(updated.Problem!);
            return View(model);
        }

        this.Success("Document details saved.");
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    [RequestSizeLimit(Program.MaxUploadRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = Program.MaxUploadRequestBytes)]
    public async Task<IActionResult> UploadVersion(Guid id, [Bind(Prefix = "Upload")] VersionUploadViewModel upload, CancellationToken cancellationToken)
    {
        if (upload.File is null || upload.File.Length == 0)
        {
            this.Error("Choose a PDF or DOCX file for the new version.");
            return RedirectToAction(nameof(Details), new { id });
        }

        await using Stream stream = upload.File.OpenReadStream();
        var result = await api.UploadVersionAsync(id, upload.ChangeNote, new FileUpload(stream, upload.File.FileName, upload.File.ContentType), cancellationToken);
        if (!result.Succeeded)
        {
            return Failed(result.Problem!, nameof(Details), new { id });
        }

        this.Success($"Version {result.Value!.CurrentVersion?.VersionNumber} uploaded and set as current. Earlier versions are preserved.");
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    public async Task<IActionResult> Archive(Guid id, CancellationToken cancellationToken)
    {
        var result = await api.ArchiveDocumentAsync(id, cancellationToken);
        if (!result.Succeeded) { return Failed(result.Problem!, nameof(Details), new { id }); }
        this.Success("The document was archived. Employees can no longer see or download it.");
        return RedirectToAction(nameof(Details), new { id });
    }

    /// <summary>Confirmation page for permanently deleting an archived document (shows what will be removed).</summary>
    [HttpGet]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var impact = await api.GetDeletionImpactAsync(id, cancellationToken);
        if (!impact.Succeeded) { return Failed(impact.Problem!, nameof(Details), new { id }); }
        return View(new DeleteDocumentViewModel(impact.Value!, new DeleteDocumentFormModel()));
    }

    [HttpPost]
    [ActionName("Delete")]
    public async Task<IActionResult> DeleteConfirmed(Guid id, [Bind(Prefix = "Form")] DeleteDocumentFormModel form, CancellationToken cancellationToken)
    {
        var result = await api.DeleteDocumentAsync(id, form.ConfirmTitle ?? string.Empty, cancellationToken);
        if (!result.Succeeded)
        {
            var impact = await api.GetDeletionImpactAsync(id, cancellationToken);
            if (!impact.Succeeded) { return Failed(result.Problem!, nameof(Index)); }
            ModelState.AddModelError("Form.ConfirmTitle", result.Problem!.Title);
            return View(new DeleteDocumentViewModel(impact.Value!, form));
        }

        DocumentDeletedResponse deleted = result.Value!;
        this.Success(deleted.FilesNotDeleted == 0
            ? $"The document was permanently deleted ({deleted.VersionsDeleted} version(s), {deleted.AnswersRemoved} assistant answer(s) removed)."
            : $"The document was permanently deleted, but {deleted.FilesNotDeleted} stored file(s) could not be removed from disk. Their identifiers are in the API log.");
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    public async Task<IActionResult> Restore(Guid id, CancellationToken cancellationToken)
    {
        var result = await api.RestoreDocumentAsync(id, cancellationToken);
        if (!result.Succeeded) { return Failed(result.Problem!, nameof(Details), new { id }); }
        this.Success("The document was restored and is visible again according to its permissions.");
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpGet]
    public async Task<IActionResult> Permissions(Guid id, string? userSearch, CancellationToken cancellationToken)
    {
        var permissions = await api.GetPermissionsAsync(id, cancellationToken);
        if (!permissions.Succeeded)
        {
            return NotFound();
        }

        return View(await BuildPermissionsAsync(permissions.Value!, userSearch, new GrantViewModel(), cancellationToken));
    }

    [HttpPost]
    public async Task<IActionResult> Grant(Guid id, GrantViewModel grant, CancellationToken cancellationToken)
    {
        Guid? principal = grant.PrincipalType == "Role" ? grant.RoleId : grant.UserId;
        if (principal is null)
        {
            this.Error(grant.PrincipalType == "Role" ? "Choose a role." : "Choose a user.");
            return RedirectToAction(nameof(Permissions), new { id });
        }

        var result = await api.GrantPermissionAsync(id, new GrantPermissionRequest(grant.PrincipalType, principal.Value, grant.AccessLevel), cancellationToken);
        if (!result.Succeeded) { return Failed(result.Problem!, nameof(Permissions), new { id }); }
        this.Success($"{grant.AccessLevel} access granted.");
        return RedirectToAction(nameof(Permissions), new { id });
    }

    [HttpPost]
    public async Task<IActionResult> Revoke(Guid id, Guid permissionId, CancellationToken cancellationToken)
    {
        var result = await api.RevokePermissionAsync(id, permissionId, cancellationToken);
        if (!result.Succeeded) { return Failed(result.Problem!, nameof(Permissions), new { id }); }
        this.Success("The grant was removed.");
        return RedirectToAction(nameof(Permissions), new { id });
    }

    private async Task<PermissionsViewModel> BuildPermissionsAsync(DocumentPermissionsResponse permissions, string? userSearch,
        GrantViewModel grant, CancellationToken cancellationToken)
    {
        var users = await api.LookupUsersAsync(userSearch, cancellationToken);
        var roles = await api.ListRolesAsync(cancellationToken);
        IReadOnlyList<(Guid, string)> roleOptions = roles.Succeeded ? roles.Value!.Select(r => (r.Id, r.Name)).ToList() : [];
        return new PermissionsViewModel(permissions, users.Succeeded ? users.Value! : [], roleOptions, userSearch, grant);
    }

    private async Task<IReadOnlyList<CategoryResponse>> CategoriesAsync(CancellationToken cancellationToken)
    {
        var categories = await api.ListCategoriesAsync(cancellationToken);
        return categories.Succeeded ? categories.Value! : [];
    }
}

public sealed class CategoriesController(PortalApiClient api) : AdminController
{
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        var categories = await api.ListCategoriesAsync(cancellationToken);
        return categories.Succeeded ? View(new CategoriesViewModel(categories.Value!, new CategoryFormViewModel())) : View("~/Views/Shared/ServiceUnavailable.cshtml");
    }

    [HttpPost]
    public async Task<IActionResult> Create([Bind(Prefix = "Form")] CategoryFormViewModel form, CancellationToken cancellationToken)
    {
        if (ModelState.IsValid)
        {
            var created = await api.CreateCategoryAsync(new CategoryRequest(form.Name, form.Description), cancellationToken);
            if (created.Succeeded)
            {
                this.Success($"Category “{created.Value!.Name}” created.");
                return RedirectToAction(nameof(Index));
            }

            ModelState.AddApiProblem(created.Problem!, "Form");
        }

        var categories = await api.ListCategoriesAsync(cancellationToken);
        return View(nameof(Index), new CategoriesViewModel(categories.Value ?? [], form));
    }

    [HttpGet]
    public async Task<IActionResult> Edit(Guid id, CancellationToken cancellationToken)
    {
        var category = await api.GetCategoryAsync(id, cancellationToken);
        return category.Succeeded
            ? View(new CategoryFormViewModel { Id = id, Name = category.Value!.Name, Description = category.Value.Description })
            : NotFound();
    }

    [HttpPost]
    public async Task<IActionResult> Edit(Guid id, CategoryFormViewModel model, CancellationToken cancellationToken)
    {
        model.Id = id;
        if (!ModelState.IsValid)
        {
            return View(model);
        }

        var updated = await api.UpdateCategoryAsync(id, new CategoryRequest(model.Name, model.Description), cancellationToken);
        if (!updated.Succeeded)
        {
            ModelState.AddApiProblem(updated.Problem!);
            return View(model);
        }

        this.Success("Category saved.");
        return RedirectToAction(nameof(Index));
    }

    /// <summary>Confirmation page: what deleting the category removes; allowed only when all its documents are archived.</summary>
    [HttpGet]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var impact = await api.GetCategoryDeletionImpactAsync(id, cancellationToken);
        if (!impact.Succeeded) { return Failed(impact.Problem!, nameof(Index)); }
        return View(new DeleteCategoryViewModel(impact.Value!, new DeleteCategoryFormModel()));
    }

    [HttpPost]
    [ActionName("Delete")]
    public async Task<IActionResult> DeleteConfirmed(Guid id, [Bind(Prefix = "Form")] DeleteCategoryFormModel form, CancellationToken cancellationToken)
    {
        var result = await api.DeleteCategoryAsync(id, form.ConfirmName ?? string.Empty, cancellationToken);
        if (!result.Succeeded)
        {
            var impact = await api.GetCategoryDeletionImpactAsync(id, cancellationToken);
            if (!impact.Succeeded) { return Failed(result.Problem!, nameof(Index)); }
            ModelState.AddModelError("Form.ConfirmName", result.Problem!.Title);
            return View(new DeleteCategoryViewModel(impact.Value!, form));
        }

        CategoryDeletedResponse deleted = result.Value!;
        this.Success(deleted.FilesNotDeleted == 0
            ? $"The category was deleted together with {deleted.DocumentsDeleted} archived document(s) ({deleted.AnswersRemoved} assistant answer(s) removed)."
            : $"The category and {deleted.DocumentsDeleted} archived document(s) were deleted, but {deleted.FilesNotDeleted} stored file(s) could not be removed from disk. Their identifiers are in the API log.");
        return RedirectToAction(nameof(Index));
    }
}

public sealed class AuditController(PortalApiClient api) : AdminController
{
    public async Task<IActionResult> Index([FromQuery] AuditFilter filter, CancellationToken cancellationToken)
    {
        DateTimeOffset? from = filter.From is { } f ? new DateTimeOffset(DateTime.SpecifyKind(f.Date, DateTimeKind.Utc)) : null;
        DateTimeOffset? to = filter.To is { } t ? new DateTimeOffset(DateTime.SpecifyKind(t.Date.AddDays(1).AddTicks(-1), DateTimeKind.Utc)) : null;
        var logs = await api.ListAuditLogsAsync(filter.Search, filter.Action, filter.Outcome, from, to, filter.Sort, filter.Direction, Math.Max(1, filter.Page), cancellationToken);
        var actions = await api.ListAuditActionsAsync(cancellationToken);
        return logs.Succeeded && actions.Succeeded
            ? View(new AuditListViewModel(logs.Value!, actions.Value!, filter))
            : View("~/Views/Shared/ServiceUnavailable.cshtml");
    }
}

public sealed class EmailController(PortalApiClient api) : AdminController
{
    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        var status = await api.GetEmailStatusAsync(cancellationToken);
        if (!status.Succeeded)
        {
            return status.Problem!.Status == StatusCodes.Status404NotFound ? View("Disabled") : View("~/Views/Shared/ServiceUnavailable.cshtml");
        }

        return View(new EmailDiagnosticsViewModel(status.Value!, null, new EmailTestViewModel(), AdministratorEmail));
    }

    [HttpPost]
    public async Task<IActionResult> Index(EmailTestViewModel form, CancellationToken cancellationToken)
    {
        var status = await api.GetEmailStatusAsync(cancellationToken);
        if (!status.Succeeded)
        {
            return status.Problem!.Status == StatusCodes.Status404NotFound ? View("Disabled") : View("~/Views/Shared/ServiceUnavailable.cshtml");
        }

        if (!ModelState.IsValid)
        {
            return View(new EmailDiagnosticsViewModel(status.Value!, null, form, AdministratorEmail));
        }

        var result = await api.RunEmailDiagnosticsAsync(new EmailDiagnosticsRequest(form.SendTestEmail,
            string.IsNullOrWhiteSpace(form.Recipient) ? null : form.Recipient.Trim()), cancellationToken);
        if (!result.Succeeded)
        {
            ModelState.AddApiProblem(result.Problem!);
            return View(new EmailDiagnosticsViewModel(status.Value!, null, form, AdministratorEmail));
        }

        return View(new EmailDiagnosticsViewModel(status.Value!, result.Value, form, AdministratorEmail));
    }

    private string AdministratorEmail => User.FindFirstValue(ClaimTypes.Email) ?? string.Empty;
}
