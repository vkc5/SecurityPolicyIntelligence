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

/// <summary>Either a full session, or (accounts with two-factor authentication) a second-factor challenge.</summary>
public sealed record LoginOutcome(LoginResponse? Session, MfaChallengeResponse? Challenge);

public interface IAuthService
{
    Task<Result<LoginOutcome>> LoginAsync(string email, string password, CancellationToken cancellationToken);

    /// <summary>Phase 5: second step of a sign-in with two-factor authentication.</summary>
    Task<Result<LoginResponse>> CompleteMfaLoginAsync(MfaLoginRequest request, CancellationToken cancellationToken);
    Task LogoutAsync(Guid userId, Guid sessionId, CancellationToken cancellationToken);
    Task<Result<CurrentUserResponse>> GetCurrentAsync(Guid userId, Guid sessionId, CancellationToken cancellationToken);
    PasswordPolicyResponse GetPasswordPolicy();
}

internal sealed class AuthService(
    UserManager<ApplicationUser> users,
    IApplicationDbContext db,
    ISessionService sessions,
    IAuditService audit,
    IMfaService mfa,
    Microsoft.Extensions.Options.IOptions<MfaOptions> mfaOptions,
    TimeProvider clock) : IAuthService
{
    /// <summary>Deliberately identical for unknown accounts, wrong passwords and lockout (no enumeration).</summary>
    public const string InvalidCredentialsMessage =
        "The email address or password is incorrect, or the account is temporarily locked. Check your details and try again later.";

    private static readonly Lazy<string> DummyHash = new(() =>
        new PasswordHasher<ApplicationUser>().HashPassword(new ApplicationUser(),
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))));

    public async Task<Result<LoginOutcome>> LoginAsync(string email, string password, CancellationToken cancellationToken)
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

        if (user.TwoFactorEnabled)
        {
            // Password verified, but no session yet: only a short-lived, single-use challenge for the second factor.
            // The failed-attempt counter is not reset until the second factor succeeds.
            string challengeToken = Base64UrlToken();
            var challenge = new MfaLoginChallenge(user.Id, Convert.ToHexStringLower(SessionService.Hash(challengeToken)), user.SecurityStamp ?? string.Empty,
                clock.GetUtcNow(), TimeSpan.FromMinutes(mfaOptions.Value.ChallengeLifetimeMinutes));
            db.MfaLoginChallenges.Add(challenge);
            await db.SaveChangesAsync(cancellationToken);
            await audit.RecordAsync(AuditActions.MfaChallengeIssued, AuditOutcome.Success, "User", user.Id.ToString(), null, actor, cancellationToken);
            return new LoginOutcome(null, new MfaChallengeResponse(true, challengeToken, challenge.ExpiresAtUtc));
        }

        Result<LoginResponse> signedIn = await SignInAsync(user, actor, null, cancellationToken);
        return signedIn.Succeeded ? new LoginOutcome(signedIn.Value, null) : signedIn.Error!;
    }

    public async Task<Result<LoginResponse>> CompleteMfaLoginAsync(MfaLoginRequest request, CancellationToken cancellationToken)
    {
        DateTimeOffset now = clock.GetUtcNow();
        string hash = Convert.ToHexStringLower(SessionService.Hash(request.ChallengeToken ?? string.Empty));
        MfaLoginChallenge? challenge = await db.MfaLoginChallenges.SingleOrDefaultAsync(c => c.TokenHash == hash, cancellationToken);
        ApplicationUser? user = challenge is null ? null : await users.FindByIdAsync(challenge.UserId.ToString());
        if (challenge is null || user is null || !challenge.IsUsable(now) || !user.TwoFactorEnabled ||
            !string.Equals(challenge.SecurityStamp, user.SecurityStamp ?? string.Empty, StringComparison.Ordinal))
        {
            await audit.RecordAsync(AuditActions.MfaFailed, AuditOutcome.Denied, "User", user?.Id.ToString(),
                Reason("challenge_invalid_or_expired"), new AuditActor(user?.Id, user?.Email), cancellationToken);
            return new AppError(ErrorKind.Unauthorized, ErrorCodes.MfaChallengeExpired, "The sign-in attempt has expired. Sign in again.");
        }

        var actor = new AuditActor(user.Id, user.Email);
        if (await users.IsLockedOutAsync(user) || user.Status != AccountStatus.Active)
        {
            challenge.RecordFailure();
            await db.SaveChangesAsync(cancellationToken);
            await audit.RecordAsync(AuditActions.MfaFailed, AuditOutcome.Denied, "User", user.Id.ToString(),
                Reason(user.Status != AccountStatus.Active ? "account_inactive" : "locked_out"), actor, cancellationToken);
            return InvalidCredentials();
        }

        SecondFactorCheck check = await mfa.VerifySecondFactorAsync(user, request.Code, cancellationToken);
        if (!check.Succeeded)
        {
            challenge.RecordFailure();
            await db.SaveChangesAsync(cancellationToken);
            await users.AccessFailedAsync(user);
            bool nowLocked = await users.IsLockedOutAsync(user);
            await audit.RecordAsync(AuditActions.MfaFailed, AuditOutcome.Failure, "User", user.Id.ToString(),
                new Dictionary<string, string?> { ["reason"] = "invalid_code", ["method"] = check.Method.ToString(), ["lockedOut"] = nowLocked ? "true" : "false" },
                actor, cancellationToken);
            return new AppError(ErrorKind.Unauthorized, ErrorCodes.InvalidMfaCode,
                "The authentication code is incorrect. Enter the current code from your authenticator app, or a recovery code.");
        }

        challenge.Complete(now);
        await db.SaveChangesAsync(cancellationToken);
        if (check.Method == SecondFactorMethod.RecoveryCode)
        {
            await audit.RecordAsync(AuditActions.MfaRecoveryCodeUsed, AuditOutcome.Success, "User", user.Id.ToString(),
                new Dictionary<string, string?> { ["operation"] = "sign_in", ["remaining"] = check.RecoveryCodesRemaining.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                actor, cancellationToken);
        }

        await audit.RecordAsync(AuditActions.MfaSucceeded, AuditOutcome.Success, "User", user.Id.ToString(),
            new Dictionary<string, string?> { ["method"] = check.Method.ToString() }, actor, cancellationToken);
        return await SignInAsync(user, actor, check.Method.ToString(), cancellationToken);
    }

    private async Task<Result<LoginResponse>> SignInAsync(ApplicationUser user, AuditActor actor, string? secondFactor, CancellationToken cancellationToken)
    {
        await users.ResetAccessFailedCountAsync(user);
        user.LastLoginAtUtc = clock.GetUtcNow();
        IdentityResult updated = await users.UpdateAsync(user);
        if (!updated.Succeeded)
        {
            return IdentityHelpers.ToValidationError(updated, "Password");
        }

        IssuedSession issued = await sessions.CreateAsync(user, cancellationToken);
        await audit.RecordAsync(AuditActions.LoginSucceeded, AuditOutcome.Success, "Session", issued.Session.Id.ToString(),
            secondFactor is null ? null : new Dictionary<string, string?> { ["secondFactor"] = secondFactor }, actor, cancellationToken);
        IReadOnlyList<string> roles = [.. await users.GetRolesAsync(user)];
        return new LoginResponse(issued.Token, issued.Session.ExpiresAtUtc, ToCurrentUser(user, roles, issued.Session));
    }

    private static string Base64UrlToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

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
            user.EmailConfirmed, session.ExpiresAtUtc, user.TwoFactorEnabled);

    private static AppError InvalidCredentials() =>
        new(ErrorKind.Unauthorized, ErrorCodes.InvalidCredentials, InvalidCredentialsMessage);

    private static Dictionary<string, string?> Reason(string reason) => new() { ["reason"] = reason };
}
