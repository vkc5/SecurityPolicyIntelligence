using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Domain.Identity;

namespace SecurityPolicy.Application.Auth;

public sealed record IssuedSession(string Token, UserSession Session);

public sealed record ValidatedSession(ApplicationUser User, UserSession Session, IReadOnlyList<string> Roles);

public interface ISessionService
{
    Task<IssuedSession> CreateAsync(ApplicationUser user, CancellationToken cancellationToken);
    Task<ValidatedSession?> ValidateAsync(string token, CancellationToken cancellationToken);
    Task RevokeAsync(Guid sessionId, string reason, CancellationToken cancellationToken);
    Task<int> RevokeAllAsync(Guid userId, string reason, CancellationToken cancellationToken);

    /// <summary>Revokes every session of the user except <paramref name="keepSessionId"/> (Phase 5: security changes).</summary>
    Task<int> RevokeOthersAsync(Guid userId, Guid? keepSessionId, string reason, CancellationToken cancellationToken);
    Task<int> CountActiveAsync(Guid userId, CancellationToken cancellationToken);
}

/// <summary>
/// Opaque reference-token sessions. The token is 256 bits from the OS CSPRNG; only its SHA-256
/// digest is persisted. Every validation re-reads the account so deactivation, lockout, role and
/// security-stamp changes take effect on the next API request.
/// </summary>
internal sealed class SessionService(
    IApplicationDbContext db,
    IOptions<SessionOptions> options,
    TimeProvider clock) : ISessionService
{
    private TimeSpan IdleTimeout => TimeSpan.FromMinutes(options.Value.IdleTimeoutMinutes);

    public async Task<IssuedSession> CreateAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        string token = Base64Url(RandomNumberGenerator.GetBytes(32));
        var session = new UserSession(user.Id, Hash(token), user.SecurityStamp ?? string.Empty,
            clock.GetUtcNow(), TimeSpan.FromHours(options.Value.AbsoluteLifetimeHours));
        db.UserSessions.Add(session);
        await db.SaveChangesAsync(cancellationToken);
        return new IssuedSession(token, session);
    }

    public async Task<ValidatedSession?> ValidateAsync(string token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length is < 32 or > 128)
        {
            return null;
        }

        byte[] hash = Hash(token);
        UserSession? session = await db.UserSessions.SingleOrDefaultAsync(s => s.TokenHash == hash, cancellationToken);
        DateTimeOffset now = clock.GetUtcNow();
        if (session is null || !session.IsUsable(now, IdleTimeout))
        {
            return null;
        }

        ApplicationUser? user = await db.Users.SingleOrDefaultAsync(u => u.Id == session.UserId, cancellationToken);
        if (user is null || user.Status != AccountStatus.Active ||
            !string.Equals(user.SecurityStamp, session.SecurityStamp, StringComparison.Ordinal) ||
            (user.LockoutEnd is { } lockoutEnd && lockoutEnd > now))
        {
            return null;
        }

        List<string> roles = await (
            from userRole in db.UserRoles
            join role in db.Roles on userRole.RoleId equals role.Id
            where userRole.UserId == user.Id
            select role.Name!).ToListAsync(cancellationToken);

        if (session.Touch(now))
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        return new ValidatedSession(user, session, roles);
    }

    public async Task RevokeAsync(Guid sessionId, string reason, CancellationToken cancellationToken)
    {
        UserSession? session = await db.UserSessions.SingleOrDefaultAsync(s => s.Id == sessionId, cancellationToken);
        if (session is not null)
        {
            session.Revoke(clock.GetUtcNow(), reason);
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task<int> RevokeAllAsync(Guid userId, string reason, CancellationToken cancellationToken)
    {
        DateTimeOffset now = clock.GetUtcNow();
        List<UserSession> sessions = await db.UserSessions
            .Where(s => s.UserId == userId && s.RevokedAtUtc == null && s.ExpiresAtUtc > now)
            .ToListAsync(cancellationToken);
        foreach (UserSession session in sessions)
        {
            session.Revoke(now, reason);
        }

        await db.SaveChangesAsync(cancellationToken);
        return sessions.Count;
    }

    public async Task<int> RevokeOthersAsync(Guid userId, Guid? keepSessionId, string reason, CancellationToken cancellationToken)
    {
        DateTimeOffset now = clock.GetUtcNow();
        List<UserSession> sessions = await db.UserSessions
            .Where(s => s.UserId == userId && s.Id != keepSessionId && s.RevokedAtUtc == null && s.ExpiresAtUtc > now)
            .ToListAsync(cancellationToken);
        foreach (UserSession session in sessions)
        {
            session.Revoke(now, reason);
        }

        await db.SaveChangesAsync(cancellationToken);
        return sessions.Count;
    }

    public async Task<int> CountActiveAsync(Guid userId, CancellationToken cancellationToken)
    {
        DateTimeOffset now = clock.GetUtcNow();
        DateTimeOffset idleCutoff = now - IdleTimeout;
        return await db.UserSessions.CountAsync(s => s.UserId == userId && s.RevokedAtUtc == null &&
            s.ExpiresAtUtc > now && s.LastSeenAtUtc > idleCutoff, cancellationToken);
    }

    internal static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
