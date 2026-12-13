using System.Globalization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Audit;
using SecurityPolicy.Application.Auth;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Application.Email;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Users;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Identity;

namespace SecurityPolicy.Application.Users;

public sealed record UserQuery(
    string? Search = null, string? Role = null, string? Status = null,
    string? Sort = null, string? Direction = null, int? Page = null, int? PageSize = null);

public interface IUserManagementService
{
    Task<PagedResponse<UserSummaryResponse>> ListAsync(UserQuery query, CancellationToken cancellationToken);
    Task<Result<UserDetailsResponse>> GetAsync(Guid id, CancellationToken cancellationToken);
    Task<Result<CreateUserResponse>> CreateAsync(CreateUserRequest request, CancellationToken cancellationToken);
    Task<Result<UserDetailsResponse>> UpdateAsync(Guid id, UpdateUserRequest request, CancellationToken cancellationToken);
    Task<Result<UserDetailsResponse>> ChangeRoleAsync(Guid id, string role, CancellationToken cancellationToken);
    Task<Result<UserDetailsResponse>> ActivateAsync(Guid id, CancellationToken cancellationToken);
    Task<Result<UserDetailsResponse>> DeactivateAsync(Guid id, CancellationToken cancellationToken);
    Task<Result<EmailDispatchResponse>> ResendInvitationAsync(Guid id, CancellationToken cancellationToken);
    Task<Result<EmailDispatchResponse>> SendPasswordResetAsync(Guid id, CancellationToken cancellationToken);
    Task<IReadOnlyList<RoleResponse>> ListRolesAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<UserLookupResponse>> LookupAsync(string? search, CancellationToken cancellationToken);
}

internal sealed class UserManagementService(
    UserManager<ApplicationUser> users,
    IApplicationDbContext db,
    ICurrentUser currentUser,
    ISessionService sessions,
    IAuditService audit,
    IEmailSender emailSender,
    IEmailQueue emailQueue,
    EmailTemplates templates,
    AppLinks links,
    IOptions<AccountTokenOptions> tokenOptions,
    TimeProvider clock) : IUserManagementService
{
    private sealed class UserRow
    {
        public ApplicationUser User { get; init; } = null!;
        public string? Role { get; init; }
    }

    public async Task<PagedResponse<UserSummaryResponse>> ListAsync(UserQuery query, CancellationToken cancellationToken)
    {
        var (page, pageSize) = Paging.Normalize(query.Page, query.PageSize);
        IQueryable<UserRow> rows = UsersWithRole();

        string? term = Paging.SearchTerm(query.Search);
        if (term is not null)
        {
            rows = rows.Where(r => r.User.NormalizedEmail!.Contains(term) ||
                (r.User.FirstName + " " + r.User.LastName).ToUpper().Contains(term));
        }

        if (SystemRoles.IsKnown(query.Role))
        {
            rows = rows.Where(r => r.Role == query.Role);
        }

        if (Enum.TryParse(query.Status, true, out AccountStatus status) && Enum.IsDefined(status))
        {
            rows = rows.Where(r => r.User.Status == status);
        }

        bool desc = Paging.IsDescending(query.Direction);
        rows = (query.Sort?.ToLowerInvariant()) switch
        {
            "email" => desc ? rows.OrderByDescending(r => r.User.NormalizedEmail) : rows.OrderBy(r => r.User.NormalizedEmail),
            "role" => desc ? rows.OrderByDescending(r => r.Role).ThenBy(r => r.User.LastName) : rows.OrderBy(r => r.Role).ThenBy(r => r.User.LastName),
            "status" => desc ? rows.OrderByDescending(r => r.User.Status).ThenBy(r => r.User.LastName) : rows.OrderBy(r => r.User.Status).ThenBy(r => r.User.LastName),
            "created" => desc ? rows.OrderByDescending(r => r.User.CreatedAtUtc) : rows.OrderBy(r => r.User.CreatedAtUtc),
            "lastlogin" => desc ? rows.OrderByDescending(r => r.User.LastLoginAtUtc) : rows.OrderBy(r => r.User.LastLoginAtUtc),
            _ => desc ? rows.OrderByDescending(r => r.User.LastName).ThenByDescending(r => r.User.FirstName)
                      : rows.OrderBy(r => r.User.LastName).ThenBy(r => r.User.FirstName)
        };

        int total = await rows.CountAsync(cancellationToken);
        List<UserRow> items = await rows.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken);
        DateTimeOffset now = clock.GetUtcNow();
        return new PagedResponse<UserSummaryResponse>(items.Select(r => new UserSummaryResponse(
            r.User.Id, r.User.Email ?? string.Empty, r.User.FirstName, r.User.LastName, r.User.FullName,
            r.Role ?? SystemRoles.Employee, r.User.Status.ToString(), r.User.EmailConfirmed,
            r.User.LockoutEnd > now, r.User.CreatedAtUtc, r.User.LastLoginAtUtc, r.User.TwoFactorEnabled)).ToList(), page, pageSize, total);
    }

    public async Task<Result<UserDetailsResponse>> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        UserRow? row = await UsersWithRole().SingleOrDefaultAsync(r => r.User.Id == id, cancellationToken);
        return row is null ? Errors.NotFound("user") : await ToDetailsAsync(row.User, row.Role, cancellationToken);
    }

    public async Task<Result<CreateUserResponse>> CreateAsync(CreateUserRequest request, CancellationToken cancellationToken)
    {
        if (!SystemRoles.IsKnown(request.Role))
        {
            return Errors.Validation("Choose a valid role.", "Role");
        }

        string email = (request.Email ?? string.Empty).Trim();
        if (await users.FindByEmailAsync(email) is not null)
        {
            return Errors.Validation(new Dictionary<string, string[]> { ["Email"] = ["An account with this email address already exists."] },
                "An account with this email address already exists.");
        }

        ApplicationUser user;
        try
        {
            user = ApplicationUser.CreatePending(email, request.FirstName, request.LastName, clock.GetUtcNow());
        }
        catch (ArgumentException exception)
        {
            return Errors.Validation(exception.Message.Split(" (Parameter")[0], exception.ParamName == "lastName" ? "LastName" : "FirstName");
        }

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            IdentityResult created = await users.CreateAsync(user);
            if (!created.Succeeded)
            {
                return IdentityHelpers.ToValidationError(created, "Email");
            }

            IdentityResult roleAdded = await users.AddToRoleAsync(user, request.Role);
            if (!roleAdded.Succeeded)
            {
                return IdentityHelpers.ToValidationError(roleAdded, "Role");
            }

            await transaction.CommitAsync(cancellationToken);
        }

        await audit.RecordAsync(AuditActions.UserCreated, AuditOutcome.Success, "User", user.Id.ToString(),
            new Dictionary<string, string?> { ["email"] = user.Email, ["role"] = request.Role }, cancellationToken: cancellationToken);
        EmailDispatchResponse invitation = await SendInvitationAsync(user, cancellationToken);
        return new CreateUserResponse((await GetAsync(user.Id, cancellationToken)).Value, invitation);
    }

    public async Task<Result<UserDetailsResponse>> UpdateAsync(Guid id, UpdateUserRequest request, CancellationToken cancellationToken)
    {
        ApplicationUser? user = await users.FindByIdAsync(id.ToString());
        if (user is null)
        {
            return Errors.NotFound("user");
        }

        try
        {
            user.Rename(request.FirstName, request.LastName, clock.GetUtcNow());
        }
        catch (ArgumentException exception)
        {
            return Errors.Validation(exception.Message.Split(" (Parameter")[0], exception.ParamName == "lastName" ? "LastName" : "FirstName");
        }

        IdentityResult updated = await users.UpdateAsync(user);
        if (!updated.Succeeded)
        {
            return IdentityHelpers.ToValidationError(updated, "FirstName");
        }

        await audit.RecordAsync(AuditActions.UserUpdated, AuditOutcome.Success, "User", user.Id.ToString(),
            new Dictionary<string, string?> { ["fields"] = "name" }, cancellationToken: cancellationToken);
        return await GetAsync(id, cancellationToken);
    }

    public async Task<Result<UserDetailsResponse>> ChangeRoleAsync(Guid id, string role, CancellationToken cancellationToken)
    {
        if (!SystemRoles.IsKnown(role))
        {
            return Errors.Validation("Choose a valid role.", "Role");
        }

        if (id == currentUser.UserId)
        {
            return Errors.Conflict("You cannot change your own role. Ask another administrator.", ErrorCodes.SelfModification);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.AcquireAdministratorChangeLockAsync(cancellationToken);
        ApplicationUser? user = await users.FindByIdAsync(id.ToString());
        if (user is null)
        {
            return Errors.NotFound("user");
        }

        IList<string> existing = await users.GetRolesAsync(user);
        if (existing.Count == 1 && existing[0] == role)
        {
            return await GetAsync(id, cancellationToken);
        }

        if (existing.Contains(SystemRoles.Administrator) && role != SystemRoles.Administrator &&
            user.Status == AccountStatus.Active && await CountOtherActiveAdministratorsAsync(user.Id, cancellationToken) == 0)
        {
            await audit.RecordAsync(AuditActions.UserRoleChanged, AuditOutcome.Denied, "User", user.Id.ToString(),
                new Dictionary<string, string?> { ["reason"] = "last_administrator" }, cancellationToken: cancellationToken);
            return LastAdministrator();
        }

        IdentityResult removed = await users.RemoveFromRolesAsync(user, existing);
        IdentityResult added = removed.Succeeded ? await users.AddToRoleAsync(user, role) : removed;
        if (!added.Succeeded)
        {
            return IdentityHelpers.ToValidationError(added, "Role");
        }

        // A new security stamp invalidates every existing session, so no stale authorization survives.
        user.UpdatedAtUtc = clock.GetUtcNow();
        await users.UpdateSecurityStampAsync(user);
        int revoked = await sessions.RevokeAllAsync(user.Id, "role_changed", cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        await audit.RecordAsync(AuditActions.UserRoleChanged, AuditOutcome.Success, "User", user.Id.ToString(),
            new Dictionary<string, string?>
            {
                ["from"] = string.Join(",", existing),
                ["to"] = role,
                ["sessionsRevoked"] = revoked.ToString(CultureInfo.InvariantCulture)
            }, cancellationToken: cancellationToken);
        return await GetAsync(id, cancellationToken);
    }

    public async Task<Result<UserDetailsResponse>> ActivateAsync(Guid id, CancellationToken cancellationToken)
    {
        ApplicationUser? user = await users.FindByIdAsync(id.ToString());
        if (user is null)
        {
            return Errors.NotFound("user");
        }

        if (user.Status == AccountStatus.Active)
        {
            return await GetAsync(id, cancellationToken);
        }

        if (user.Status == AccountStatus.PendingActivation || !await users.HasPasswordAsync(user))
        {
            return Errors.Conflict("This account has not accepted its invitation yet. Resend the invitation instead.");
        }

        user.Activate(clock.GetUtcNow());
        IdentityResult updated = await users.UpdateAsync(user);
        if (!updated.Succeeded)
        {
            return IdentityHelpers.ToValidationError(updated, "Status");
        }

        bool notified = emailQueue.TryEnqueue(templates.AccountStatusChanged(user.Email!, user.FirstName, true, clock.GetUtcNow()));
        await audit.RecordAsync(AuditActions.UserActivated, AuditOutcome.Success, "User", user.Id.ToString(),
            new Dictionary<string, string?> { ["notification"] = notified ? "queued" : "not_queued" }, cancellationToken: cancellationToken);
        return await GetAsync(id, cancellationToken);
    }

    public async Task<Result<UserDetailsResponse>> DeactivateAsync(Guid id, CancellationToken cancellationToken)
    {
        if (id == currentUser.UserId)
        {
            return Errors.Conflict("You cannot deactivate your own account.", ErrorCodes.SelfModification);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.AcquireAdministratorChangeLockAsync(cancellationToken);
        ApplicationUser? user = await users.FindByIdAsync(id.ToString());
        if (user is null)
        {
            return Errors.NotFound("user");
        }

        if (user.Status == AccountStatus.Deactivated)
        {
            return await GetAsync(id, cancellationToken);
        }

        if (user.Status == AccountStatus.Active && await users.IsInRoleAsync(user, SystemRoles.Administrator) &&
            await CountOtherActiveAdministratorsAsync(user.Id, cancellationToken) == 0)
        {
            await audit.RecordAsync(AuditActions.UserDeactivated, AuditOutcome.Denied, "User", user.Id.ToString(),
                new Dictionary<string, string?> { ["reason"] = "last_administrator" }, cancellationToken: cancellationToken);
            return LastAdministrator();
        }

        bool wasActive = user.Status == AccountStatus.Active;
        user.Deactivate(clock.GetUtcNow());
        IdentityResult updated = await users.UpdateAsync(user);
        if (!updated.Succeeded)
        {
            return IdentityHelpers.ToValidationError(updated, "Status");
        }

        // Rotating the stamp kills sessions and also invalidates any outstanding invitation or reset link.
        await users.UpdateSecurityStampAsync(user);
        int revoked = await sessions.RevokeAllAsync(user.Id, "account_deactivated", cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        bool notified = wasActive &&
            emailQueue.TryEnqueue(templates.AccountStatusChanged(user.Email!, user.FirstName, false, clock.GetUtcNow()));
        await audit.RecordAsync(AuditActions.UserDeactivated, AuditOutcome.Success, "User", user.Id.ToString(),
            new Dictionary<string, string?>
            {
                ["sessionsRevoked"] = revoked.ToString(CultureInfo.InvariantCulture),
                ["notification"] = notified ? "queued" : "not_sent"
            }, cancellationToken: cancellationToken);
        return await GetAsync(id, cancellationToken);
    }

    public async Task<Result<EmailDispatchResponse>> ResendInvitationAsync(Guid id, CancellationToken cancellationToken)
    {
        ApplicationUser? user = await users.FindByIdAsync(id.ToString());
        if (user is null)
        {
            return Errors.NotFound("user");
        }

        if (user.Status != AccountStatus.PendingActivation)
        {
            return Errors.Conflict("Invitations can only be resent to accounts that are pending activation.");
        }

        // Invalidate every previously issued invitation link before issuing a new one.
        await users.UpdateSecurityStampAsync(user);
        return await SendInvitationAsync(user, cancellationToken);
    }

    public async Task<Result<EmailDispatchResponse>> SendPasswordResetAsync(Guid id, CancellationToken cancellationToken)
    {
        ApplicationUser? user = await users.FindByIdAsync(id.ToString());
        if (user is null)
        {
            return Errors.NotFound("user");
        }

        if (user.Status != AccountStatus.Active)
        {
            return Errors.Conflict("Password resets can only be sent to active accounts.");
        }

        string token = await users.GeneratePasswordResetTokenAsync(user);
        EmailSendResult sent = await emailSender.SendAsync(templates.PasswordReset(user.Email!, user.FirstName,
            links.ResetPassword(user.Id, token), clock.GetUtcNow().AddHours(tokenOptions.Value.DefaultLifetimeHours)), cancellationToken);
        var metadata = AccountService.EmailMetadata(sent);
        metadata["initiatedBy"] = "administrator";
        await audit.RecordAsync(AuditActions.PasswordResetRequested, sent.Succeeded ? AuditOutcome.Success : AuditOutcome.Failure,
            "User", user.Id.ToString(), metadata, cancellationToken: cancellationToken);
        return AccountService.ToDispatch(sent, "A password reset email was submitted.");
    }

    public async Task<IReadOnlyList<RoleResponse>> ListRolesAsync(CancellationToken cancellationToken)
    {
        var counts = await (
            from role in db.Roles
            select new { role.Id, role.Name, Count = db.UserRoles.Count(ur => ur.RoleId == role.Id) }).ToListAsync(cancellationToken);
        return counts.Where(c => SystemRoles.IsKnown(c.Name))
            .OrderBy(c => c.Name)
            .Select(c => new RoleResponse(c.Id, c.Name!, SystemRoles.Describe(c.Name!), c.Count)).ToList();
    }

    public async Task<IReadOnlyList<UserLookupResponse>> LookupAsync(string? search, CancellationToken cancellationToken)
    {
        IQueryable<UserRow> rows = UsersWithRole().Where(r => r.User.Status != AccountStatus.Deactivated);
        string? term = Paging.SearchTerm(search);
        if (term is not null)
        {
            rows = rows.Where(r => r.User.NormalizedEmail!.Contains(term) ||
                (r.User.FirstName + " " + r.User.LastName).ToUpper().Contains(term));
        }

        List<UserRow> items = await rows.OrderBy(r => r.User.LastName).ThenBy(r => r.User.FirstName).Take(50).ToListAsync(cancellationToken);
        return items.Select(r => new UserLookupResponse(r.User.Id, r.User.FullName, r.User.Email ?? string.Empty,
            r.Role ?? SystemRoles.Employee, r.User.Status.ToString())).ToList();
    }

    private async Task<EmailDispatchResponse> SendInvitationAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        DateTimeOffset now = clock.GetUtcNow();
        string token = await users.GenerateUserTokenAsync(user, AccountTokenOptions.InvitationProvider, AccountTokenOptions.InvitationPurpose);
        EmailMessage message = templates.Invitation(user.Email!, user.FirstName, links.AcceptInvitation(user.Id, token),
            now.AddHours(tokenOptions.Value.InvitationLifetimeHours));
        EmailSendResult sent = await emailSender.SendAsync(message, cancellationToken);
        if (sent.Succeeded)
        {
            user.InvitationSentAtUtc = now;
            user.UpdatedAtUtc = now;
            await users.UpdateAsync(user);
        }

        await audit.RecordAsync(AuditActions.UserInvited, sent.Succeeded ? AuditOutcome.Success : AuditOutcome.Failure,
            "User", user.Id.ToString(), AccountService.EmailMetadata(sent), cancellationToken: cancellationToken);
        return AccountService.ToDispatch(sent, "The invitation email was submitted.");
    }

    private IQueryable<UserRow> UsersWithRole() =>
        from user in db.Users.AsNoTracking()
        select new UserRow
        {
            User = user,
            Role =
            (from userRole in db.UserRoles
             join role in db.Roles on userRole.RoleId equals role.Id
             where userRole.UserId == user.Id
             select role.Name).FirstOrDefault()
        };

    private Task<int> CountOtherActiveAdministratorsAsync(Guid excludedUserId, CancellationToken cancellationToken) =>
        (from user in db.Users
         join userRole in db.UserRoles on user.Id equals userRole.UserId
         join role in db.Roles on userRole.RoleId equals role.Id
         where role.Name == SystemRoles.Administrator && user.Status == AccountStatus.Active && user.Id != excludedUserId
         select user.Id).CountAsync(cancellationToken);

    private async Task<UserDetailsResponse> ToDetailsAsync(ApplicationUser user, string? role, CancellationToken cancellationToken) =>
        new(user.Id, user.Email ?? string.Empty, user.FirstName, user.LastName, user.FullName,
            role ?? SystemRoles.Employee, user.Status.ToString(), user.EmailConfirmed, user.LockoutEnd > clock.GetUtcNow(),
            user.CreatedAtUtc, user.UpdatedAtUtc, user.LastLoginAtUtc, user.ActivatedAtUtc, user.DeactivatedAtUtc,
            user.InvitationSentAtUtc, await sessions.CountActiveAsync(user.Id, cancellationToken), user.TwoFactorEnabled);

    private static AppError LastAdministrator() =>
        Errors.Conflict("This is the last active administrator. Assign another active administrator first.", ErrorCodes.LastAdministrator);
}
