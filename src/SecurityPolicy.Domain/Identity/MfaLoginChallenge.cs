namespace SecurityPolicy.Domain.Identity;

/// <summary>
/// Phase 5: the pending second step of a sign-in for an account with two-factor authentication. Created only after
/// the password was verified; it is not a session and grants no access. Only the SHA-256 hash of the random challenge
/// token is stored. A challenge is single-use, expires quickly and is invalidated after a few wrong codes.
/// </summary>
public sealed class MfaLoginChallenge
{
    public const int MaximumAttempts = 5;

    private MfaLoginChallenge() { }

    public MfaLoginChallenge(Guid userId, string tokenHash, string securityStamp, DateTimeOffset now, TimeSpan lifetime)
    {
        if (tokenHash.Length != 64 || !tokenHash.All(Uri.IsHexDigit))
        {
            throw new ArgumentException("A hexadecimal SHA-256 hash is required.", nameof(tokenHash));
        }

        Id = Guid.NewGuid();
        UserId = userId;
        TokenHash = tokenHash.ToLowerInvariant();
        SecurityStamp = securityStamp ?? string.Empty;
        CreatedAtUtc = now;
        ExpiresAtUtc = now + lifetime;
    }

    public Guid Id { get; private set; }
    public Guid UserId { get; private set; }
    public string TokenHash { get; private set; } = string.Empty;

    /// <summary>Security stamp when the password was verified: a password or MFA change meanwhile voids the challenge.</summary>
    public string SecurityStamp { get; private set; } = string.Empty;

    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset ExpiresAtUtc { get; private set; }
    public int FailedAttempts { get; private set; }
    public DateTimeOffset? CompletedAtUtc { get; private set; }

    public bool IsUsable(DateTimeOffset now) => CompletedAtUtc is null && FailedAttempts < MaximumAttempts && now < ExpiresAtUtc;

    public void RecordFailure() => FailedAttempts++;

    public void Complete(DateTimeOffset now) => CompletedAtUtc = now;
}
