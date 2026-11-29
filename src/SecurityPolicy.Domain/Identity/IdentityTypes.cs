using Microsoft.AspNetCore.Identity;

namespace SecurityPolicy.Domain.Identity;

public enum AccountStatus
{
    PendingActivation = 0,
    Active = 1,
    Deactivated = 2
}

public sealed class ApplicationRole : IdentityRole<Guid>
{
    public ApplicationRole() { }

    public ApplicationRole(string name, string description)
    {
        Id = Guid.NewGuid();
        Name = name;
        Description = description;
    }

    public string Description { get; set; } = string.Empty;
}

/// <summary>The only roles the system recognises. Clients can never introduce new role names.</summary>
public static class SystemRoles
{
    public const string Administrator = "Administrator";
    public const string Employee = "Employee";

    public static readonly IReadOnlyList<string> All = [Administrator, Employee];

    public static bool IsKnown(string? role) =>
        role is not null && All.Contains(role, StringComparer.Ordinal);

    public static string Describe(string role) => role switch
    {
        Administrator => "Full administration of users, documents, permissions and audit records.",
        Employee => "Access to the employee dashboard, own profile and authorized documents.",
        _ => string.Empty
    };
}

/// <summary>
/// Server-side API session. Only a SHA-256 hash of the random bearer token is stored, so a
/// database read does not reveal usable credentials. The security stamp snapshot makes every
/// session invalid as soon as Identity rotates the user's stamp (password, role or status change).
/// </summary>
public sealed class UserSession
{
    private UserSession() { }

    public UserSession(Guid userId, byte[] tokenHash, string securityStamp, DateTimeOffset now, TimeSpan absoluteLifetime)
    {
        if (tokenHash is not { Length: 32 })
        {
            throw new ArgumentException("A SHA-256 token hash is required.", nameof(tokenHash));
        }

        Id = Guid.NewGuid();
        UserId = userId;
        TokenHash = tokenHash;
        SecurityStamp = securityStamp;
        CreatedAtUtc = now;
        LastSeenAtUtc = now;
        ExpiresAtUtc = now.Add(absoluteLifetime);
    }

    public Guid Id { get; private set; }
    public Guid UserId { get; private set; }
    public byte[] TokenHash { get; private set; } = [];
    public string SecurityStamp { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset LastSeenAtUtc { get; private set; }
    public DateTimeOffset ExpiresAtUtc { get; private set; }
    public DateTimeOffset? RevokedAtUtc { get; private set; }
    public string? RevocationReason { get; private set; }

    public bool IsUsable(DateTimeOffset now, TimeSpan idleTimeout) =>
        RevokedAtUtc is null && now < ExpiresAtUtc && now < LastSeenAtUtc.Add(idleTimeout);

    public bool Touch(DateTimeOffset now)
    {
        if (now - LastSeenAtUtc < TimeSpan.FromMinutes(1))
        {
            return false;
        }

        LastSeenAtUtc = now;
        return true;
    }

    public void Revoke(DateTimeOffset now, string reason)
    {
        if (RevokedAtUtc is not null)
        {
            return;
        }

        RevokedAtUtc = now;
        RevocationReason = reason.Length > 64 ? reason[..64] : reason;
    }
}
