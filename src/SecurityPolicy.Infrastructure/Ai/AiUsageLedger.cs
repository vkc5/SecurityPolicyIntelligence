using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Ai;
using SecurityPolicy.Domain.Ai;
using SecurityPolicy.Infrastructure.Persistence;

namespace SecurityPolicy.Infrastructure.Ai;

/// <summary>
/// Budget reservations and usage records for external generation. Each reservation runs in its own short transaction
/// under a PostgreSQL advisory lock, so concurrent requests — in this process or another API instance — cannot both
/// pass the limit check. Requests in flight count at their maximum cost; requests whose outcome was never recorded
/// (process stopped) stay counted at that maximum. Uses its own context: it never saves the caller's pending changes.
/// </summary>
public sealed class AiUsageLedger(IDbContextFactory<ApplicationDbContext> contexts, IOptions<AiOptions> options, TimeProvider clock,
    ILogger<AiUsageLedger> logger) : IAiUsageLedger
{
    public async Task<Guid> ReserveAsync(UsageReservation reservation, CancellationToken cancellationToken)
    {
        await using ApplicationDbContext db = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0})", [ApplicationDbContext.AiBudgetLockKey], cancellationToken);
        decimal limit = await LimitAsync(db, cancellationToken);
        decimal counted = await CountedAsync(db, cancellationToken);
        if (counted + reservation.MaximumCostUsd > limit)
        {
            logger.LogWarning("External AI request refused: the application spending limit would be exceeded.");
            throw new AiProviderException(AiFailureKind.BudgetExhausted, string.Create(CultureInfo.InvariantCulture,
                $"The application spending limit for external AI ({limit:0.00} USD) has been reached. An administrator can review usage and the limit."));
        }

        var record = new AiUsageRecord(reservation.Provider, reservation.Model, reservation.Operation, reservation.Thinking, reservation.Attempt,
            reservation.MaximumCostUsd, reservation.EvaluationRunId, clock.GetUtcNow());
        db.AiUsageRecords.Add(record);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return record.Id;
    }

    public async Task CompleteAsync(Guid reservationId, UsageCompletion completion)
    {
        try
        {
            // Always recorded, even when the caller's request was cancelled.
            await using ApplicationDbContext db = await contexts.CreateDbContextAsync(CancellationToken.None);
            AiUsageRecord? record = await db.AiUsageRecords.SingleOrDefaultAsync(r => r.Id == reservationId, CancellationToken.None);
            if (record is null || record.Status != AiUsageStatus.Reserved)
            {
                return;
            }

            if (completion.Succeeded)
            {
                record.Succeed(completion.InputTokens, completion.OutputTokens, completion.CacheHitTokens, completion.CacheMissTokens, completion.ReasoningTokens,
                    completion.UsageReported, completion.EstimatedCostUsd, completion.Peak, completion.DurationMilliseconds, clock.GetUtcNow());
            }
            else
            {
                record.Fail(completion.FailureKind ?? "Failed", completion.MayHaveBeenBilled, completion.DurationMilliseconds, clock.GetUtcNow());
            }

            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception exception) when (exception is DbUpdateException or InvalidOperationException or Npgsql.NpgsqlException)
        {
            // The reservation stays counted at its maximum cost (conservative); never breaks the caller.
            logger.LogError("Usage record {UsageRecordId} could not be completed ({ExceptionType}); it stays counted at its reserved cost.", reservationId,
                exception.GetType().Name);
        }
    }

    public async Task<BudgetState> GetBudgetAsync(CancellationToken cancellationToken)
    {
        await using ApplicationDbContext db = await contexts.CreateDbContextAsync(cancellationToken);
        decimal limit = await LimitAsync(db, cancellationToken);
        decimal committed = await db.AiUsageRecords.Where(r => r.Status != AiUsageStatus.Reserved)
            .SumAsync(r => r.EstimatedCostUsd ?? r.ReservedCostUsd, cancellationToken);
        decimal inFlight = await db.AiUsageRecords.Where(r => r.Status == AiUsageStatus.Reserved).SumAsync(r => r.ReservedCostUsd, cancellationToken);
        return new BudgetState(limit, committed, inFlight);
    }

    private async Task<decimal> LimitAsync(ApplicationDbContext db, CancellationToken cancellationToken) =>
        await db.AiProviderSettings.AsNoTracking().Where(s => s.Id == AiProviderSettings.SingletonId).Select(s => (decimal?)s.SpendingLimitUsd)
            .SingleOrDefaultAsync(cancellationToken) ?? options.Value.DeepSeek.SpendingLimitUsd;

    private static Task<decimal> CountedAsync(ApplicationDbContext db, CancellationToken cancellationToken) =>
        db.AiUsageRecords.SumAsync(r => r.Status == AiUsageStatus.Reserved ? r.ReservedCostUsd : r.EstimatedCostUsd ?? r.ReservedCostUsd, cancellationToken);
}
