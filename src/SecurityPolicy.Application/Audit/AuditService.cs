using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Contracts.Administration;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Domain.Audit;

namespace SecurityPolicy.Application.Audit;

/// <summary>Explicit actor, used where no authenticated caller exists yet (login, bootstrap).</summary>
public sealed record AuditActor(Guid? UserId, string? Email);

public sealed record AuditQuery(
    string? Search = null,
    string? Action = null,
    string? Outcome = null,
    string? EntityType = null,
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null,
    string? Sort = null,
    string? Direction = null,
    int? Page = null,
    int? PageSize = null);

public interface IAuditService
{
    Task RecordAsync(string action, AuditOutcome outcome, string? entityType = null, string? entityId = null,
        IReadOnlyDictionary<string, string?>? metadata = null, AuditActor? actor = null,
        CancellationToken cancellationToken = default);

    Task<PagedResponse<AuditLogResponse>> QueryAsync(AuditQuery query, CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> ListActionsAsync(CancellationToken cancellationToken);
}

internal sealed class AuditService(
    IAuditStore store,
    IApplicationDbContext db,
    ICurrentUser currentUser,
    IRequestContext requestContext,
    TimeProvider clock,
    ILogger<AuditService> logger) : IAuditService
{
    public async Task RecordAsync(string action, AuditOutcome outcome, string? entityType = null, string? entityId = null,
        IReadOnlyDictionary<string, string?>? metadata = null, AuditActor? actor = null,
        CancellationToken cancellationToken = default)
    {
        var record = new AuditLog(action, outcome, clock.GetUtcNow(),
            actor?.UserId ?? currentUser.UserId, actor?.Email ?? currentUser.Email,
            entityType, entityId, requestContext.IpAddress, requestContext.TraceId, metadata);
        try
        {
            // A cancelled request must not prevent recording what already happened.
            await store.AppendAsync(record, CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Audit failure is logged loudly but never exposes record content or breaks the caller.
            logger.LogError("Audit record {AuditAction} could not be persisted ({ExceptionType}).",
                action, exception.GetType().Name);
        }
    }

    public async Task<PagedResponse<AuditLogResponse>> QueryAsync(AuditQuery query, CancellationToken cancellationToken)
    {
        var (page, pageSize) = Paging.Normalize(query.Page, query.PageSize);
        IQueryable<AuditLog> logs = db.AuditLogs.AsNoTracking();

        string? term = Paging.SearchTerm(query.Search);
        if (term is not null)
        {
            logs = logs.Where(log =>
                (log.ActorEmail != null && log.ActorEmail.ToUpper().Contains(term)) ||
                log.Action.ToUpper().Contains(term) ||
                (log.EntityId != null && log.EntityId.ToUpper().Contains(term)) ||
                (log.IpAddress != null && log.IpAddress.Contains(term)));
        }

        if (!string.IsNullOrWhiteSpace(query.Action))
        {
            logs = logs.Where(log => log.Action == query.Action);
        }

        if (Enum.TryParse(query.Outcome, true, out AuditOutcome outcome) && Enum.IsDefined(outcome))
        {
            logs = logs.Where(log => log.Outcome == outcome);
        }

        if (!string.IsNullOrWhiteSpace(query.EntityType))
        {
            logs = logs.Where(log => log.EntityType == query.EntityType);
        }

        if (query.FromUtc is { } from)
        {
            logs = logs.Where(log => log.TimestampUtc >= from);
        }

        if (query.ToUtc is { } to)
        {
            logs = logs.Where(log => log.TimestampUtc <= to);
        }

        bool descending = query.Direction is null || Paging.IsDescending(query.Direction);
        logs = (query.Sort?.ToLowerInvariant()) switch
        {
            "action" => descending ? logs.OrderByDescending(l => l.Action).ThenByDescending(l => l.Id) : logs.OrderBy(l => l.Action).ThenBy(l => l.Id),
            "actor" => descending ? logs.OrderByDescending(l => l.ActorEmail).ThenByDescending(l => l.Id) : logs.OrderBy(l => l.ActorEmail).ThenBy(l => l.Id),
            "outcome" => descending ? logs.OrderByDescending(l => l.Outcome).ThenByDescending(l => l.Id) : logs.OrderBy(l => l.Outcome).ThenBy(l => l.Id),
            _ => descending ? logs.OrderByDescending(l => l.TimestampUtc).ThenByDescending(l => l.Id) : logs.OrderBy(l => l.TimestampUtc).ThenBy(l => l.Id)
        };

        int total = await logs.CountAsync(cancellationToken);
        List<AuditLog> items = await logs.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken);
        return new PagedResponse<AuditLogResponse>(items.Select(ToResponse).ToList(), page, pageSize, total);
    }

    public async Task<IReadOnlyList<string>> ListActionsAsync(CancellationToken cancellationToken) =>
        await db.AuditLogs.AsNoTracking().Select(l => l.Action).Distinct().OrderBy(a => a).ToListAsync(cancellationToken);

    internal static AuditLogResponse ToResponse(AuditLog log) =>
        new(log.Id, log.TimestampUtc, log.ActorUserId, log.ActorEmail, log.Action, log.EntityType, log.EntityId,
            log.Outcome.ToString(), log.IpAddress,
            (IReadOnlyDictionary<string, string?>?)log.Metadata ?? new Dictionary<string, string?>());
}
