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
    DateTimeOffset SessionExpiresAtUtc);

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
    DateTimeOffset? LastLoginAtUtc);

public sealed record PasswordPolicyResponse(
    int MinimumLength, bool RequireUppercase, bool RequireLowercase, bool RequireDigit,
    bool RequireNonAlphanumeric, int RequiredUniqueChars);
