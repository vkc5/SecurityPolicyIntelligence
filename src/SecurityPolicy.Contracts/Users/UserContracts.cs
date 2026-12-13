using System.ComponentModel.DataAnnotations;
using SecurityPolicy.Contracts.Common;

namespace SecurityPolicy.Contracts.Users;

public sealed record UserSummaryResponse(
    Guid Id,
    string Email,
    string FirstName,
    string LastName,
    string FullName,
    string Role,
    string Status,
    bool EmailConfirmed,
    bool IsLockedOut,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? LastLoginAtUtc,
    bool TwoFactorEnabled = false);

public sealed record UserDetailsResponse(
    Guid Id,
    string Email,
    string FirstName,
    string LastName,
    string FullName,
    string Role,
    string Status,
    bool EmailConfirmed,
    bool IsLockedOut,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? LastLoginAtUtc,
    DateTimeOffset? ActivatedAtUtc,
    DateTimeOffset? DeactivatedAtUtc,
    DateTimeOffset? InvitationSentAtUtc,
    int ActiveSessionCount,
    bool TwoFactorEnabled = false);

public sealed record CreateUserRequest(
    [Required, EmailAddress, StringLength(256)] string Email,
    [Required, StringLength(100)] string FirstName,
    [Required, StringLength(100)] string LastName,
    [Required, StringLength(50)] string Role);

public sealed record CreateUserResponse(UserDetailsResponse User, EmailDispatchResponse Invitation);

public sealed record UpdateUserRequest(
    [Required, StringLength(100)] string FirstName,
    [Required, StringLength(100)] string LastName);

public sealed record ChangeRoleRequest([Required, StringLength(50)] string Role);

public sealed record RoleResponse(Guid Id, string Name, string Description, int UserCount);

/// <summary>Minimal directory entry used by administrators when granting document permissions.</summary>
public sealed record UserLookupResponse(Guid Id, string FullName, string Email, string Role, string Status);
