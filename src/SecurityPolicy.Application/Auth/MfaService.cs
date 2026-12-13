using System.Globalization;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Audit;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Application.Notifications;
using SecurityPolicy.Contracts.Auth;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Identity;
using SecurityPolicy.Domain.Notifications;

namespace SecurityPolicy.Application.Auth;

/// <summary>Protects authenticator keys at rest (ASP.NET Core Data Protection in the infrastructure).</summary>
public interface IMfaSecretProtector
{
    string Protect(string value);

    /// <summary>Null when the value cannot be unprotected (key ring lost or value tampered with).</summary>
    string? Unprotect(string value);
}

public interface IMfaService
{
    Task<Result<MfaStatusResponse>> GetStatusAsync(Guid userId, CancellationToken cancellationToken);
    Task<Result<MfaSetupResponse>> BeginSetupAsync(Guid userId, MfaSetupRequest request, CancellationToken cancellationToken);
    Task<Result<MfaSetupResponse>> GetPendingSetupAsync(Guid userId, CancellationToken cancellationToken);
    Task<Result<MfaRecoveryCodesResponse>> ConfirmSetupAsync(Guid userId, Guid? sessionId, MfaConfirmRequest request, CancellationToken cancellationToken);
    Task<Result> DisableAsync(Guid userId, Guid? sessionId, MfaVerifyRequest request, CancellationToken cancellationToken);
    Task<Result<MfaRecoveryCodesResponse>> RegenerateRecoveryCodesAsync(Guid userId, MfaVerifyRequest request, CancellationToken cancellationToken);
    Task<Result> ResetByAdministratorAsync(Guid administratorId, Guid userId, AdminMfaResetRequest request, CancellationToken cancellationToken);

    /// <summary>Checks a second factor (authenticator code or unused recovery code) and consumes it when valid.</summary>
    Task<SecondFactorCheck> VerifySecondFactorAsync(ApplicationUser user, string code, CancellationToken cancellationToken);
}

public enum SecondFactorMethod
{
    None,
    Authenticator,
    RecoveryCode
}

public sealed record SecondFactorCheck(bool Succeeded, SecondFactorMethod Method, int RecoveryCodesRemaining);

public sealed class MfaOptions
{
    public const string SectionName = "Mfa";

    /// <summary>Issuer shown in authenticator apps.</summary>
    public string Issuer { get; set; } = "VirtuThinko Security Policy Intelligence";

    public int ChallengeLifetimeMinutes { get; set; } = 5;
    public int SetupLifetimeMinutes { get; set; } = 15;
}

/// <summary>
/// Optional TOTP two-factor authentication on top of ASP.NET Core Identity (the <c>TwoFactorEnabled</c> flag and the
/// user-token table). Authenticator keys are stored protected with Data Protection; recovery codes only as hashes. Codes
/// are single-use (the last accepted time step is stored), every change needs re-authentication, and nothing secret is
/// ever logged, audited, returned to administrators or included in notifications.
/// </summary>
internal sealed class MfaService(
    UserManager<ApplicationUser> users,
    ISessionService sessions,
    IMfaSecretProtector protector,
    IAuditService audit,
    INotificationPublisher notifications,
    IOptions<MfaOptions> options,
    TimeProvider clock) : IMfaService
{
    internal const string Provider = "[SPI.Mfa]";
    private const string KeyName = "AuthenticatorKey";
    private const string PendingKeyName = "PendingAuthenticatorKey";
    private const string RecoveryName = "RecoveryCodes";
    private const string LastStepName = "LastTimeStep";

    public async Task<Result<MfaStatusResponse>> GetStatusAsync(Guid userId, CancellationToken cancellationToken)
    {
        ApplicationUser? user = await ActiveUserAsync(userId);
        if (user is null)
        {
            return Errors.NotFound("account");
        }

        return new MfaStatusResponse(user.TwoFactorEnabled, user.TwoFactorEnabled ? (await RecoveryHashesAsync(user)).Count : 0,
            !user.TwoFactorEnabled && await PendingKeyAsync(user) is not null);
    }

    public async Task<Result<MfaSetupResponse>> BeginSetupAsync(Guid userId, MfaSetupRequest request, CancellationToken cancellationToken)
    {
        ApplicationUser? user = await ActiveUserAsync(userId);
        if (user is null)
        {
            return Errors.NotFound("account");
        }

        if (user.TwoFactorEnabled)
        {
            return Errors.Conflict("Two-factor authentication is already turned on. Turn it off first to set up a different authenticator.", ErrorCodes.MfaState);
        }

        if (!await CheckPasswordAsync(user, request.CurrentPassword, "setup", cancellationToken))
        {
            return Errors.Validation("The current password is incorrect.", nameof(request.CurrentPassword));
        }

        string key = Base32.Encode(System.Security.Cryptography.RandomNumberGenerator.GetBytes(20));
        DateTimeOffset now = clock.GetUtcNow();
        await users.SetAuthenticationTokenAsync(user, Provider, PendingKeyName,
            protector.Protect(now.UtcTicks.ToString(CultureInfo.InvariantCulture) + "|" + key));
        return Setup(user, key, now);
    }

    public async Task<Result<MfaSetupResponse>> GetPendingSetupAsync(Guid userId, CancellationToken cancellationToken)
    {
        ApplicationUser? user = await ActiveUserAsync(userId);
        if (user is null)
        {
            return Errors.NotFound("account");
        }

        (string Key, DateTimeOffset Created)? pending = user.TwoFactorEnabled ? null : await PendingKeyAsync(user);
        return pending is { } p ? Setup(user, p.Key, p.Created) : Errors.NotFound("pending authenticator setup");
    }

    public async Task<Result<MfaRecoveryCodesResponse>> ConfirmSetupAsync(Guid userId, Guid? sessionId, MfaConfirmRequest request,
        CancellationToken cancellationToken)
    {
        ApplicationUser? user = await ActiveUserAsync(userId);
        if (user is null)
        {
            return Errors.NotFound("account");
        }

        if (user.TwoFactorEnabled)
        {
            return Errors.Conflict("Two-factor authentication is already turned on.", ErrorCodes.MfaState);
        }

        (string Key, DateTimeOffset Created)? pending = await PendingKeyAsync(user);
        if (pending is null)
        {
            return Errors.Conflict("The setup has expired. Start the setup again.", ErrorCodes.MfaState);
        }

        long? step = Totp.Verify(Base32.Decode(pending.Value.Key), request.Code, clock.GetUtcNow(), null);
        if (step is null)
        {
            await audit.RecordAsync(AuditActions.MfaEnabled, AuditOutcome.Failure, "User", user.Id.ToString(),
                new Dictionary<string, string?> { ["reason"] = "invalid_code" }, cancellationToken: cancellationToken);
            return new AppError(ErrorKind.Validation, ErrorCodes.InvalidMfaCode,
                "The code is incorrect. Check that the time on your device is correct and enter the current code.",
                new Dictionary<string, string[]> { [nameof(request.Code)] = ["The code is incorrect."] });
        }

        // Activation only after a verified code. TwoFactorEnabled is set directly so the security stamp (and with it
        // the caller's own session) stays valid; other sessions are revoked explicitly below.
        await users.SetAuthenticationTokenAsync(user, Provider, KeyName, protector.Protect(pending.Value.Key));
        await users.SetAuthenticationTokenAsync(user, Provider, LastStepName, step.Value.ToString(CultureInfo.InvariantCulture));
        await users.RemoveAuthenticationTokenAsync(user, Provider, PendingKeyName);
        IReadOnlyList<string> codes = RecoveryCodes.Generate();
        await users.SetAuthenticationTokenAsync(user, Provider, RecoveryName, string.Join(';', codes.Select(RecoveryCodes.Hash)));
        user.TwoFactorEnabled = true;
        IdentityResult updated = await users.UpdateAsync(user);
        if (!updated.Succeeded)
        {
            return Errors.Conflict("The account was changed by another request. Try again.", ErrorCodes.MfaState);
        }

        int revoked = await sessions.RevokeOthersAsync(user.Id, sessionId, "mfa_enabled", cancellationToken);
        await audit.RecordAsync(AuditActions.MfaEnabled, AuditOutcome.Success, "User", user.Id.ToString(),
            new Dictionary<string, string?> { ["otherSessionsRevoked"] = revoked.ToString(CultureInfo.InvariantCulture) },
            cancellationToken: cancellationToken);
        await notifications.PublishAccountAsync(user.Id, NotificationType.MfaEnabled, cancellationToken);
        return new MfaRecoveryCodesResponse(codes);
    }

    public async Task<Result> DisableAsync(Guid userId, Guid? sessionId, MfaVerifyRequest request, CancellationToken cancellationToken)
    {
        Result<ApplicationUser> verified = await ReauthenticateAsync(userId, request, "disable", cancellationToken);
        if (!verified.Succeeded)
        {
            return verified.Error!;
        }

        ApplicationUser user = verified.Value;
        await ClearAsync(user);
        user.TwoFactorEnabled = false;
        await users.UpdateAsync(user);
        await sessions.RevokeOthersAsync(user.Id, sessionId, "mfa_disabled", cancellationToken);
        await audit.RecordAsync(AuditActions.MfaDisabled, AuditOutcome.Success, "User", user.Id.ToString(), cancellationToken: cancellationToken);
        await notifications.PublishAccountAsync(user.Id, NotificationType.MfaDisabled, cancellationToken);
        return Result.Success();
    }

    public async Task<Result<MfaRecoveryCodesResponse>> RegenerateRecoveryCodesAsync(Guid userId, MfaVerifyRequest request,
        CancellationToken cancellationToken)
    {
        Result<ApplicationUser> verified = await ReauthenticateAsync(userId, request, "regenerate_recovery_codes", cancellationToken);
        if (!verified.Succeeded)
        {
            return verified.Error!;
        }

        IReadOnlyList<string> codes = RecoveryCodes.Generate();
        await users.SetAuthenticationTokenAsync(verified.Value, Provider, RecoveryName, string.Join(';', codes.Select(RecoveryCodes.Hash)));
        await audit.RecordAsync(AuditActions.MfaRecoveryCodesRegenerated, AuditOutcome.Success, "User", userId.ToString(),
            cancellationToken: cancellationToken);
        await notifications.PublishAccountAsync(userId, NotificationType.MfaRecoveryCodesRegenerated, cancellationToken);
        return new MfaRecoveryCodesResponse(codes);
    }

    public async Task<Result> ResetByAdministratorAsync(Guid administratorId, Guid userId, AdminMfaResetRequest request,
        CancellationToken cancellationToken)
    {
        if (administratorId == userId)
        {
            return Errors.Validation("Use your own security settings to change your two-factor authentication.", "UserId");
        }

        ApplicationUser? administrator = await users.FindByIdAsync(administratorId.ToString());
        if (administrator is null || !await users.IsInRoleAsync(administrator, SystemRoles.Administrator))
        {
            return Errors.Forbidden();
        }

        if (!await CheckPasswordAsync(administrator, request.AdministratorPassword, "administrator_reset", cancellationToken))
        {
            return Errors.Validation("Your password is incorrect.", nameof(request.AdministratorPassword));
        }

        ApplicationUser? user = await users.FindByIdAsync(userId.ToString());
        if (user is null)
        {
            return Errors.NotFound("user");
        }

        if (!user.TwoFactorEnabled && await PendingKeyAsync(user) is null)
        {
            return Errors.Conflict("This user has not turned on two-factor authentication.", ErrorCodes.MfaState);
        }

        await ClearAsync(user);
        user.TwoFactorEnabled = false;
        await users.UpdateAsync(user);
        // The account's sessions and pending sign-in challenges end: the next sign-in uses the password only.
        await users.UpdateSecurityStampAsync(user);
        await sessions.RevokeAllAsync(user.Id, "mfa_reset", cancellationToken);
        await audit.RecordAsync(AuditActions.MfaReset, AuditOutcome.Success, "User", user.Id.ToString(),
            new Dictionary<string, string?> { ["reason"] = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim() },
            cancellationToken: cancellationToken);
        await notifications.PublishAccountAsync(user.Id, NotificationType.MfaResetByAdministrator, cancellationToken);
        return Result.Success();
    }

    public async Task<SecondFactorCheck> VerifySecondFactorAsync(ApplicationUser user, string code, CancellationToken cancellationToken)
    {
        if (!user.TwoFactorEnabled)
        {
            return new SecondFactorCheck(false, SecondFactorMethod.None, 0);
        }

        string normalized = Totp.Normalize(code);
        if (normalized.Length == Totp.Digits && normalized.All(char.IsAsciiDigit))
        {
            string? stored = await users.GetAuthenticationTokenAsync(user, Provider, KeyName);
            string? key = stored is null ? null : protector.Unprotect(stored);
            if (key is null)
            {
                return new SecondFactorCheck(false, SecondFactorMethod.Authenticator, 0);
            }

            string? last = await users.GetAuthenticationTokenAsync(user, Provider, LastStepName);
            long? lastStep = long.TryParse(last, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) ? parsed : null;
            long? step = Totp.Verify(Base32.Decode(key), normalized, clock.GetUtcNow(), lastStep);
            if (step is null)
            {
                return new SecondFactorCheck(false, SecondFactorMethod.Authenticator, 0);
            }

            // Optimistic concurrency on the user row: of two simultaneous uses of one code, only one succeeds.
            IdentityResult saved = await users.SetAuthenticationTokenAsync(user, Provider, LastStepName, step.Value.ToString(CultureInfo.InvariantCulture));
            return new SecondFactorCheck(saved.Succeeded, SecondFactorMethod.Authenticator, 0);
        }

        if (!RecoveryCodes.LooksLikeRecoveryCode(code))
        {
            return new SecondFactorCheck(false, SecondFactorMethod.None, 0);
        }

        List<string> hashes = await RecoveryHashesAsync(user);
        string hash = RecoveryCodes.Hash(code);
        if (!hashes.Remove(hash))
        {
            return new SecondFactorCheck(false, SecondFactorMethod.RecoveryCode, hashes.Count);
        }

        IdentityResult consumed = await users.SetAuthenticationTokenAsync(user, Provider, RecoveryName, string.Join(';', hashes));
        return new SecondFactorCheck(consumed.Succeeded, SecondFactorMethod.RecoveryCode, hashes.Count);
    }

    private async Task<Result<ApplicationUser>> ReauthenticateAsync(Guid userId, MfaVerifyRequest request, string operation,
        CancellationToken cancellationToken)
    {
        ApplicationUser? user = await ActiveUserAsync(userId);
        if (user is null)
        {
            return Errors.NotFound("account");
        }

        if (!user.TwoFactorEnabled)
        {
            return Errors.Conflict("Two-factor authentication is not turned on.", ErrorCodes.MfaState);
        }

        if (!await CheckPasswordAsync(user, request.CurrentPassword, operation, cancellationToken))
        {
            return Errors.Validation("The current password is incorrect.", nameof(request.CurrentPassword));
        }

        SecondFactorCheck check = await VerifySecondFactorAsync(user, request.Code, cancellationToken);
        if (!check.Succeeded)
        {
            await users.AccessFailedAsync(user);
            await audit.RecordAsync(AuditActions.MfaFailed, AuditOutcome.Failure, "User", user.Id.ToString(),
                new Dictionary<string, string?> { ["operation"] = operation }, cancellationToken: cancellationToken);
            return new AppError(ErrorKind.Validation, ErrorCodes.InvalidMfaCode, "The authentication code is incorrect.",
                new Dictionary<string, string[]> { [nameof(request.Code)] = ["The authentication code is incorrect."] });
        }

        if (check.Method == SecondFactorMethod.RecoveryCode)
        {
            await audit.RecordAsync(AuditActions.MfaRecoveryCodeUsed, AuditOutcome.Success, "User", user.Id.ToString(),
                new Dictionary<string, string?> { ["operation"] = operation, ["remaining"] = check.RecoveryCodesRemaining.ToString(CultureInfo.InvariantCulture) },
                cancellationToken: cancellationToken);
        }

        return user;
    }

    private async Task<bool> CheckPasswordAsync(ApplicationUser user, string? password, string operation, CancellationToken cancellationToken)
    {
        if (await users.IsLockedOutAsync(user) || !await users.CheckPasswordAsync(user, password ?? string.Empty))
        {
            await users.AccessFailedAsync(user);
            await audit.RecordAsync(AuditActions.MfaFailed, AuditOutcome.Failure, "User", user.Id.ToString(),
                new Dictionary<string, string?> { ["operation"] = operation, ["reason"] = "wrong_password" }, cancellationToken: cancellationToken);
            return false;
        }

        return true;
    }

    private async Task ClearAsync(ApplicationUser user)
    {
        foreach (string name in new[] { KeyName, PendingKeyName, RecoveryName, LastStepName })
        {
            await users.RemoveAuthenticationTokenAsync(user, Provider, name);
        }
    }

    private async Task<ApplicationUser?> ActiveUserAsync(Guid userId)
    {
        ApplicationUser? user = await users.FindByIdAsync(userId.ToString());
        return user is { Status: AccountStatus.Active } ? user : null;
    }

    private async Task<List<string>> RecoveryHashesAsync(ApplicationUser user) =>
        ((await users.GetAuthenticationTokenAsync(user, Provider, RecoveryName)) ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();

    private async Task<(string Key, DateTimeOffset Created)?> PendingKeyAsync(ApplicationUser user)
    {
        string? stored = await users.GetAuthenticationTokenAsync(user, Provider, PendingKeyName);
        string? value = stored is null ? null : protector.Unprotect(stored);
        string[]? parts = value?.Split('|', 2);
        if (parts is not { Length: 2 } || !long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long ticks))
        {
            return null;
        }

        var created = new DateTimeOffset(ticks, TimeSpan.Zero);
        return clock.GetUtcNow() - created > TimeSpan.FromMinutes(options.Value.SetupLifetimeMinutes) ? null : (parts[1], created);
    }

    private MfaSetupResponse Setup(ApplicationUser user, string key, DateTimeOffset created) =>
        new(Base32.Group(key), Totp.AuthenticatorUri(options.Value.Issuer, user.Email ?? user.Id.ToString(), key),
            created.AddMinutes(options.Value.SetupLifetimeMinutes));
}
