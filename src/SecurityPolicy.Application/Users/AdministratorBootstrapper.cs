using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Audit;
using SecurityPolicy.Application.Auth;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Identity;

namespace SecurityPolicy.Application.Users;

public enum BootstrapOutcome
{
    Created,
    AlreadyExists,
    Rejected
}

public sealed record BootstrapResult(BootstrapOutcome Outcome, string Message, Guid? UserId = null);

public interface IAdministratorBootstrapper
{
    Task<BootstrapResult> BootstrapAsync(string email, string password, string firstName, string lastName, CancellationToken cancellationToken);
}

/// <summary>
/// Creates the first administrator. Idempotent: re-running with the same email changes nothing and
/// never resets an existing password. Refuses to create a second administrator or to promote an
/// existing non-administrator account, so it cannot be used for privilege escalation.
/// </summary>
internal sealed class AdministratorBootstrapper(
    UserManager<ApplicationUser> users,
    IApplicationDbContext db,
    IAuditService audit,
    TimeProvider clock) : IAdministratorBootstrapper
{
    public async Task<BootstrapResult> BootstrapAsync(string email, string password, string firstName, string lastName,
        CancellationToken cancellationToken)
    {
        email = (email ?? string.Empty).Trim();
        if (email.Length is 0 or > 256 || !new EmailAddressAttribute().IsValid(email))
        {
            return new BootstrapResult(BootstrapOutcome.Rejected, "A valid administrator email address is required.");
        }

        if (!await db.Roles.AnyAsync(r => r.Name == SystemRoles.Administrator, cancellationToken))
        {
            return new BootstrapResult(BootstrapOutcome.Rejected,
                "The Administrator role does not exist. Apply the database migrations first.");
        }

        ApplicationUser? existing = await users.FindByEmailAsync(email);
        if (existing is not null)
        {
            if (await users.IsInRoleAsync(existing, SystemRoles.Administrator))
            {
                return new BootstrapResult(BootstrapOutcome.AlreadyExists,
                    "An administrator with this email already exists. No changes were made and the password was not modified.", existing.Id);
            }

            return new BootstrapResult(BootstrapOutcome.Rejected,
                "An account with this email already exists but is not an administrator. Bootstrap does not promote existing accounts.");
        }

        bool administratorExists = await (
            from userRole in db.UserRoles
            join role in db.Roles on userRole.RoleId equals role.Id
            where role.Name == SystemRoles.Administrator
            select userRole.UserId).AnyAsync(cancellationToken);
        if (administratorExists)
        {
            return new BootstrapResult(BootstrapOutcome.Rejected,
                "An administrator already exists. Sign in as that administrator and invite additional users from User Management.");
        }

        ApplicationUser user;
        try
        {
            user = ApplicationUser.CreatePending(email, firstName, lastName, clock.GetUtcNow());
        }
        catch (ArgumentException)
        {
            return new BootstrapResult(BootstrapOutcome.Rejected, "First and last names must be 1–100 printable characters.");
        }

        IdentityResult policy = await IdentityHelpers.ValidatePasswordAsync(users, user, password ?? string.Empty);
        if (!policy.Succeeded)
        {
            return new BootstrapResult(BootstrapOutcome.Rejected,
                "The password does not meet the policy: " + string.Join(" ", policy.Errors.Select(e => e.Description)));
        }

        // The operator supplied this address directly, but ownership has not been proven by email,
        // so EmailConfirmed stays false until the administrator verifies it from My Profile.
        user.Activate(clock.GetUtcNow());
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            IdentityResult created = await users.CreateAsync(user, password!);
            IdentityResult roleAdded = created.Succeeded ? await users.AddToRoleAsync(user, SystemRoles.Administrator) : created;
            if (!roleAdded.Succeeded)
            {
                return new BootstrapResult(BootstrapOutcome.Rejected,
                    "The administrator could not be created: " + string.Join(" ", roleAdded.Errors.Select(e => e.Description)));
            }

            await transaction.CommitAsync(cancellationToken);
        }

        await audit.RecordAsync(AuditActions.AdministratorBootstrapped, AuditOutcome.Success, "User", user.Id.ToString(),
            new Dictionary<string, string?> { ["email"] = user.Email, ["via"] = "command_line" },
            new AuditActor(null, "bootstrap"), cancellationToken);
        return new BootstrapResult(BootstrapOutcome.Created, "The administrator account was created and is active.", user.Id);
    }
}
