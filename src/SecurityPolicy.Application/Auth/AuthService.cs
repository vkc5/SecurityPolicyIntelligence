using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Audit;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Contracts.Auth;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Identity;

namespace SecurityPolicy.Application.Auth;

public interface IAuthService
{
    Task<Result<LoginResponse>> LoginAsync(string email, string password, CancellationToken cancellationToken);
    Task LogoutAsync(Guid userId, Guid sessionId, CancellationToken cancellationToken);
    Task<Result<CurrentUserResponse>> GetCurrentAsync(Guid userId, Guid sessionId, CancellationToken cancellationToken);
    PasswordPolicyResponse GetPasswordPolicy();
}

internal sealed class AuthService(
    UserManager<ApplicationUser> users,
    IApplicationDbContext db,
    ISessionService sessions,
    IAuditService audit,
    TimeProvider clock) : IAuthService
{
    /// <summary>Deliberately identical for unknown accounts, wrong passwords and lockout (no enumeration).</summary>
    public const string InvalidCredentialsMessage =
        "The email address or password is incorrect, or the account is temporarily locked. Check your details and try again later.";

    private static readonly Lazy<string> DummyHash = new(() =>
        new PasswordHasher<ApplicationUser>().HashPassword(new ApplicationUser(),
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))));

    public async Task<Result<LoginResponse>> LoginAsync(string email, string password, CancellationToken cancellationToken)
    {
        string normalizedEmail = (email ?? string.Empty).Trim();
        var actor = new AuditActor(null, normalizedEmail.Length > 256 ? normalizedEmail[..256] : normalizedEmail);
        ApplicationUser? user = normalizedEmail.Length == 0 ? null : await users.FindByEmailAsync(normalizedEmail);

        if (user is null)
        {
            // Spend comparable hashing time so response timing does not reveal account existence.
            users.PasswordHasher.VerifyHashedPassword(new ApplicationUser(), DummyHash.Value, password ?? string.Empty);
            await audit.RecordAsync(AuditActions.LoginFailed, AuditOutcome.Failure, "User", null,
                Reason("unknown_account"), actor, cancellationToken);
            return InvalidCredentials();
        }

        actor = new AuditActor(user.Id, user.Email);
        if (await users.IsLockedOutAsync(user))
        {
            users.PasswordHasher.VerifyHashedPassword(user, DummyHash.Value, password ?? string.Empty);
            await audit.RecordAsync(AuditActions.LoginFailed, AuditOutcome.Denied, "User", user.Id.ToString(),
                Reason("locked_out"), actor, cancellationToken);
            return InvalidCredentials();
        }

        if (!await users.CheckPasswordAsync(user, password ?? string.Empty))
        {
            await users.AccessFailedAsync(user);
            bool nowLocked = await users.IsLockedOutAsync(user);
            await audit.RecordAsync(AuditActions.LoginFailed, AuditOutcome.Failure, "User", user.Id.ToString(),
                new Dictionary<string, string?> { ["reason"] = "wrong_password", ["lockedOut"] = nowLocked ? "true" : "false" },
                actor, cancellationToken);
            return InvalidCredentials();
        }

        if (user.Status != AccountStatus.Active)
        {
            // Only reachable with the correct password, so revealing inactivity does not enable enumeration.
            await audit.RecordAsync(AuditActions.LoginFailed, AuditOutcome.Denied, "User", user.Id.ToString(),
                Reason("account_" + user.Status.ToString().ToLowerInvariant()), actor, cancellationToken);
            return new AppError(ErrorKind.Forbidden, ErrorCodes.AccountInactive,
                "This account is not active. Contact your administrator for assistance.");
        }

        await users.ResetAccessFailedCountAsync(user);
        user.LastLoginAtUtc = clock.GetUtcNow();
        IdentityResult updated = await users.UpdateAsync(user);
        if (!updated.Succeeded)
        {
            return IdentityHelpers.ToValidationError(updated, "Password");
        }

        IssuedSession issued = await sessions.CreateAsync(user, cancellationToken);
        await audit.RecordAsync(AuditActions.LoginSucceeded, AuditOutcome.Success, "Session", issued.Session.Id.ToString(),
            null, actor, cancellationToken);
        IReadOnlyList<string> roles = [.. await users.GetRolesAsync(user)];
        return new LoginResponse(issued.Token, issued.Session.ExpiresAtUtc, ToCurrentUser(user, roles, issued.Session));
    }

    public async Task LogoutAsync(Guid userId, Guid sessionId, CancellationToken cancellationToken)
    {
        await sessions.RevokeAsync(sessionId, "logout", cancellationToken);
        await audit.RecordAsync(AuditActions.Logout, AuditOutcome.Success, "Session", sessionId.ToString(),
            cancellationToken: cancellationToken);
    }

    public async Task<Result<CurrentUserResponse>> GetCurrentAsync(Guid userId, Guid sessionId, CancellationToken cancellationToken)
    {
        ApplicationUser? user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId, cancellationToken);
        UserSession? session = await db.UserSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId, cancellationToken);
        if (user is null || session is null)
        {
            return Errors.NotFound("session");
        }

        List<string> roles = await (
            from userRole in db.UserRoles
            join role in db.Roles on userRole.RoleId equals role.Id
            where userRole.UserId == userId
            select role.Name!).ToListAsync(cancellationToken);
        return ToCurrentUser(user, roles, session);
    }

    public PasswordPolicyResponse GetPasswordPolicy()
    {
        PasswordOptions password = users.Options.Password;
        return new PasswordPolicyResponse(password.RequiredLength, password.RequireUppercase, password.RequireLowercase,
            password.RequireDigit, password.RequireNonAlphanumeric, password.RequiredUniqueChars);
    }

    internal static CurrentUserResponse ToCurrentUser(ApplicationUser user, IReadOnlyList<string> roles, UserSession session) =>
        new(user.Id, user.Email ?? string.Empty, user.FirstName, user.LastName, user.FullName, roles,
            user.EmailConfirmed, session.ExpiresAtUtc);

    private static AppError InvalidCredentials() =>
        new(ErrorKind.Unauthorized, ErrorCodes.InvalidCredentials, InvalidCredentialsMessage);

    private static Dictionary<string, string?> Reason(string reason) => new() { ["reason"] = reason };
}
