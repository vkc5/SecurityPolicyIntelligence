using System.ComponentModel.DataAnnotations;

namespace SecurityPolicy.Contracts.Auth;

public sealed record LoginRequest(
    [Required, EmailAddress, StringLength(256)] string Email,
    [Required, StringLength(256)] string Password);

/// <summary>The session token is returned only to the server-side MVC host, never to browser script.</summary>
public sealed record LoginResponse(string SessionToken, DateTimeOffset ExpiresAtUtc, CurrentUserResponse User);

public sealed record CurrentUserResponse(
    Guid Id,
    string Email,
    string FirstName,
    string LastName,
    string FullName,
    IReadOnlyList<string> Roles,
    bool EmailConfirmed,
    DateTimeOffset SessionExpiresAtUtc,
    bool TwoFactorEnabled = false);

public sealed record ForgotPasswordRequest(
    [Required, EmailAddress, StringLength(256)] string Email);

public sealed record ResetPasswordRequest(
    [Required] Guid UserId,
    [Required, StringLength(2048)] string Token,
    [Required, StringLength(256)] string NewPassword);

public sealed record TokenValidationRequest(
    [Required] Guid UserId,
    [Required, StringLength(2048)] string Token);

public sealed record InvitationInfoResponse(string Email, string FirstName, string LastName);

public sealed record AcceptInvitationRequest(
    [Required] Guid UserId,
    [Required, StringLength(2048)] string Token,
    [Required, StringLength(256)] string Password);

public sealed record ConfirmEmailRequest(
    [Required] Guid UserId,
    [Required, StringLength(2048)] string Token);

public sealed record ChangePasswordRequest(
    [Required, StringLength(256)] string CurrentPassword,
    [Required, StringLength(256)] string NewPassword);

/// <summary>Changing a password revokes every session; the caller receives a fresh one.</summary>
public sealed record ChangePasswordResponse(string SessionToken, DateTimeOffset ExpiresAtUtc);

public sealed record UpdateProfileRequest(
    [Required, StringLength(100)] string FirstName,
    [Required, StringLength(100)] string LastName);

public sealed record ProfileResponse(
    Guid Id,
    string Email,
    string FirstName,
    string LastName,
    string FullName,
    string Role,
    string Status,
    bool EmailConfirmed,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? LastLoginAtUtc,
    bool TwoFactorEnabled = false);

public sealed record PasswordPolicyResponse(
    int MinimumLength, bool RequireUppercase, bool RequireLowercase, bool RequireDigit,
    bool RequireNonAlphanumeric, int RequiredUniqueChars);

// ---- Phase 5: two-factor authentication (TOTP) ----

/// <summary>
/// Returned with HTTP 202 by the login endpoint when the account uses two-factor authentication. The password was
/// correct, but no session exists yet: the challenge token only allows one call to the second-factor endpoint.
/// </summary>
public sealed record MfaChallengeResponse(bool MfaRequired, string ChallengeToken, DateTimeOffset ExpiresAtUtc);

/// <param name="Code">A 6-digit authenticator code, or one of the single-use recovery codes.</param>
public sealed record MfaLoginRequest(
    [Required, StringLength(200)] string ChallengeToken,
    [Required, StringLength(32)] string Code);

public sealed record MfaStatusResponse(bool Enabled, int RecoveryCodesRemaining, bool SetupPending);

public sealed record MfaSetupRequest([Required, StringLength(256)] string CurrentPassword);

/// <summary>
/// Returned only to the account owner while setting up an authenticator. The key is never shown again after setup and
/// is never available to administrators. The web host renders <see cref="AuthenticatorUri"/> as a QR code locally.
/// </summary>
public sealed record MfaSetupResponse(string ManualEntryKey, string AuthenticatorUri, DateTimeOffset ExpiresAtUtc);

public sealed record MfaConfirmRequest([Required, StringLength(32)] string Code);

/// <summary>Shown once. Only hashes are stored.</summary>
public sealed record MfaRecoveryCodesResponse(IReadOnlyList<string> RecoveryCodes);

/// <summary>Re-authentication for disabling MFA or regenerating recovery codes: the password and a current code.</summary>
public sealed record MfaVerifyRequest(
    [Required, StringLength(256)] string CurrentPassword,
    [Required, StringLength(32)] string Code);

/// <summary>An administrator removes a user's MFA (lost device). Requires the administrator's own password.</summary>
public sealed record AdminMfaResetRequest(
    [Required, StringLength(256)] string AdministratorPassword,
    [StringLength(300)] string? Reason);
