using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using SecurityPolicy.Api.Extensions;
using SecurityPolicy.Api.Security;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Audit;
using SecurityPolicy.Application.Documents;
using SecurityPolicy.Application.Users;
using SecurityPolicy.Contracts.Administration;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Users;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Infrastructure.Email;

namespace SecurityPolicy.Api.Controllers;

[ApiController]
[Route("api/v1/users")]
[Authorize(Policy = Policies.Administrator)]
[Produces("application/json")]
public sealed class UsersController(IUserManagementService users) : ControllerBase
{
    [HttpGet]
    public Task<PagedResponse<UserSummaryResponse>> List([FromQuery] string? search, [FromQuery] string? role,
        [FromQuery] string? status, [FromQuery] string? sort, [FromQuery] string? direction,
        [FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken cancellationToken) =>
        users.ListAsync(new UserQuery(search, role, status, sort, direction, page, pageSize), cancellationToken);

    [HttpGet("lookup")]
    public Task<IReadOnlyList<UserLookupResponse>> Lookup([FromQuery] string? search, CancellationToken cancellationToken) =>
        users.LookupAsync(search, cancellationToken);

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<UserDetailsResponse>> Get(Guid id, CancellationToken cancellationToken) =>
        this.ToActionResult(await users.GetAsync(id, cancellationToken));

    /// <summary>Creates a pending account and submits an invitation email. No password is ever generated or sent.</summary>
    [HttpPost]
    [ProducesResponseType<CreateUserResponse>(StatusCodes.Status201Created)]
    public async Task<ActionResult<CreateUserResponse>> Create(CreateUserRequest request, CancellationToken cancellationToken)
    {
        var result = await users.CreateAsync(request, cancellationToken);
        return result.Succeeded
            ? CreatedAtAction(nameof(Get), new { id = result.Value.User.Id }, result.Value)
            : this.Problem(result.Error!);
    }

    [HttpPut("{id:guid}")]
    public async Task<ActionResult<UserDetailsResponse>> Update(Guid id, UpdateUserRequest request, CancellationToken cancellationToken) =>
        this.ToActionResult(await users.UpdateAsync(id, request, cancellationToken));

    [HttpPut("{id:guid}/role")]
    public async Task<ActionResult<UserDetailsResponse>> ChangeRole(Guid id, ChangeRoleRequest request, CancellationToken cancellationToken) =>
        this.ToActionResult(await users.ChangeRoleAsync(id, request.Role, cancellationToken));

    [HttpPost("{id:guid}/activate")]
    public async Task<ActionResult<UserDetailsResponse>> Activate(Guid id, CancellationToken cancellationToken) =>
        this.ToActionResult(await users.ActivateAsync(id, cancellationToken));

    [HttpPost("{id:guid}/deactivate")]
    public async Task<ActionResult<UserDetailsResponse>> Deactivate(Guid id, CancellationToken cancellationToken) =>
        this.ToActionResult(await users.DeactivateAsync(id, cancellationToken));

    [HttpPost("{id:guid}/invitation")]
    public async Task<ActionResult<EmailDispatchResponse>> ResendInvitation(Guid id, CancellationToken cancellationToken) =>
        this.ToActionResult(await users.ResendInvitationAsync(id, cancellationToken));

    [HttpPost("{id:guid}/password-reset")]
    public async Task<ActionResult<EmailDispatchResponse>> SendPasswordReset(Guid id, CancellationToken cancellationToken) =>
        this.ToActionResult(await users.SendPasswordResetAsync(id, cancellationToken));
}

[ApiController]
[Route("api/v1/roles")]
[Authorize(Policy = Policies.Administrator)]
[Produces("application/json")]
public sealed class RolesController(IUserManagementService users) : ControllerBase
{
    [HttpGet]
    public Task<IReadOnlyList<RoleResponse>> List(CancellationToken cancellationToken) => users.ListRolesAsync(cancellationToken);
}

[ApiController]
[Route("api/v1/audit-logs")]
[Authorize(Policy = Policies.Administrator)]
[Produces("application/json")]
public sealed class AuditLogsController(IAuditService audit) : ControllerBase
{
    [HttpGet]
    public Task<PagedResponse<AuditLogResponse>> List([FromQuery] string? search, [FromQuery] string? action,
        [FromQuery] string? outcome, [FromQuery] string? entityType, [FromQuery] DateTimeOffset? fromUtc,
        [FromQuery] DateTimeOffset? toUtc, [FromQuery] string? sort, [FromQuery] string? direction,
        [FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken cancellationToken) =>
        audit.QueryAsync(new AuditQuery(search, action, outcome, entityType, fromUtc, toUtc, sort, direction, page, pageSize), cancellationToken);

    [HttpGet("actions")]
    public Task<IReadOnlyList<string>> Actions(CancellationToken cancellationToken) => audit.ListActionsAsync(cancellationToken);
}

[ApiController]
[Route("api/v1/dashboard")]
[Produces("application/json")]
public sealed class DashboardController(IDashboardService dashboard) : ControllerBase
{
    [Authorize(Policy = Policies.Administrator)]
    [HttpGet("administrator")]
    public Task<AdminDashboardResponse> Administrator(CancellationToken cancellationToken) => dashboard.GetAdministratorAsync(cancellationToken);

    /// <summary>Counts and lists are filtered by the caller's document access.</summary>
    [HttpGet("employee")]
    public Task<EmployeeDashboardResponse> Employee(CancellationToken cancellationToken) => dashboard.GetEmployeeAsync(cancellationToken);
}

/// <summary>Administrator-only SMTP diagnostics; disabled (404) unless Email:DiagnosticsEnabled is true.</summary>
[ApiController]
[Route("api/v1/email-diagnostics")]
[Authorize(Policy = Policies.Administrator)]
[Produces("application/json")]
public sealed class EmailDiagnosticsController(
    IEmailDiagnostics diagnostics,
    IOptionsMonitor<EmailOptions> options,
    IAuditService audit) : ControllerBase
{
    [HttpGet]
    public ActionResult<EmailConfigurationStatusResponse> Status() =>
        options.CurrentValue.DiagnosticsEnabled ? diagnostics.GetStatus() : NotFound();

    [HttpPost]
    public async Task<ActionResult<EmailDiagnosticsResponse>> Run(EmailDiagnosticsRequest request, CancellationToken cancellationToken)
    {
        if (!options.CurrentValue.DiagnosticsEnabled)
        {
            return NotFound();
        }

        string administrator = User.FindFirstValue(ClaimTypes.Email) ?? string.Empty;
        string? recipient = request.Recipient?.Trim();
        if (request.SendTestEmail)
        {
            recipient = string.IsNullOrEmpty(recipient) ? administrator : recipient;
            bool approved = string.Equals(recipient, administrator, StringComparison.OrdinalIgnoreCase) ||
                options.CurrentValue.DiagnosticsAllowedRecipients.Any(r => string.Equals(r?.Trim(), recipient, StringComparison.OrdinalIgnoreCase));
            if (!approved)
            {
                return this.Problem(Application.Common.Errors.Validation(
                    "Test emails may only be sent to your own address or an address listed in Email:DiagnosticsAllowedRecipients.", "Recipient"));
            }
        }

        EmailDiagnosticsResponse response = await diagnostics.RunAsync(request.SendTestEmail, recipient, administrator, cancellationToken);
        await audit.RecordAsync(AuditActions.EmailDiagnosticsRun, response.Succeeded ? AuditOutcome.Success : AuditOutcome.Failure,
            "Email", "diagnostics", new Dictionary<string, string?>
            {
                ["testEmailRequested"] = request.SendTestEmail ? "true" : "false",
                ["testEmailAccepted"] = response.TestEmailAccepted?.ToString(),
                ["failedStep"] = response.Steps.FirstOrDefault(s => s.Status == "Failed")?.Name
            }, cancellationToken: CancellationToken.None);
        return response;
    }
}
