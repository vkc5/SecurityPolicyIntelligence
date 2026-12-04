using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Ai;
using SecurityPolicy.Application.Audit;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Application.Documents;
using SecurityPolicy.Contracts.Ai;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Domain.Ai;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Documents;

namespace SecurityPolicy.Application.Indexing;

public static class IndexStates
{
    public const string NotProcessed = "NotProcessed";
    public const string NotIndexed = "NotIndexed";
    public const string Pending = "Pending";
    public const string Running = "Running";
    public const string Indexed = "Indexed";
    public const string Outdated = "Outdated";
    public const string Failed = "Failed";
    public const string Cancelled = "Cancelled";

    public static readonly string[] All = [NotProcessed, NotIndexed, Pending, Running, Indexed, Outdated, Failed, Cancelled];
}

/// <summary>Administrator indexing management. Every operation re-checks the Administrator role.</summary>
public interface IIndexingService
{
    Task<Result<IndexingSummaryResponse>> GetSummaryAsync(CancellationToken cancellationToken);
    Task<Result<PagedResponse<IndexingVersionResponse>>> ListVersionsAsync(string? state, string? search, int? page, CancellationToken cancellationToken);
    Task<Result<PagedResponse<IndexingJobResponse>>> ListJobsAsync(string? status, int? page, CancellationToken cancellationToken);
    Task<Result<IndexingJobResponse>> RequestAsync(Guid versionId, CancellationToken cancellationToken);
    Task<Result<IndexingJobResponse>> RetryAsync(Guid jobId, CancellationToken cancellationToken);
    Task<Result<IndexingJobResponse>> CancelAsync(Guid jobId, CancellationToken cancellationToken);
    Task<Result<IndexingBatchResponse>> BatchAsync(IndexingBatchRequest request, CancellationToken cancellationToken);
}

internal sealed class IndexingService(
    IApplicationDbContext db,
    IAccessSubjectResolver subjects,
    IEmbeddingJobQueue queue,
    IEmbeddingSignal signal,
    IEmbeddingProvider provider,
    IAuditService audit,
    IOptions<AiOptions> options,
    TimeProvider clock) : IIndexingService
{
    private const int PageSize = 25;

    private sealed record VersionState(
        Guid DocumentId, string Title, string CategoryName, Guid VersionId, int VersionNumber, Guid? ResultId, int? Generation,
        int ChunkCount, int Embedded, EmbeddingJob? Latest, string State, bool Outdated);

    public async Task<Result<IndexingSummaryResponse>> GetSummaryAsync(CancellationToken cancellationToken)
    {
        if (await RequireAdministratorAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        List<VersionState> states = await StatesAsync(cancellationToken);
        string space = provider.Model.Space;
        var jobCounts = await db.EmbeddingJobs.Where(j => j.EmbeddingSpace == space).GroupBy(j => j.Status)
            .Select(g => new { g.Key, Count = g.Count() }).ToListAsync(cancellationToken);
        int Jobs(EmbeddingJobStatus s) => jobCounts.SingleOrDefault(c => c.Key == s)?.Count ?? 0;
        int failedLatest = states.Count(s => s.State == IndexStates.Failed);
        return new IndexingSummaryResponse(space, states.Count, states.Count(s => s.State == IndexStates.Indexed),
            states.Count(s => s.State is IndexStates.NotIndexed or IndexStates.Failed or IndexStates.Cancelled),
            states.Count(s => s.State == IndexStates.Outdated),
            states.Where(s => s.State is IndexStates.Indexed or IndexStates.Outdated).Sum(s => s.Embedded),
            states.Where(s => s.ResultId is not null).Sum(s => s.ChunkCount),
            Jobs(EmbeddingJobStatus.Pending), Jobs(EmbeddingJobStatus.Running), failedLatest, options.Value.Indexing.BatchMaximumSize);
    }

    public async Task<Result<PagedResponse<IndexingVersionResponse>>> ListVersionsAsync(string? state, string? search, int? page,
        CancellationToken cancellationToken)
    {
        if (await RequireAdministratorAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        IEnumerable<VersionState> states = await StatesAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(state) && IndexStates.All.Contains(state, StringComparer.OrdinalIgnoreCase))
        {
            states = states.Where(s => string.Equals(s.State, state, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            string term = search.Trim();
            states = states.Where(s => s.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                s.CategoryName.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        List<VersionState> list = states.OrderBy(s => s.Title, StringComparer.OrdinalIgnoreCase).ToList();
        int p = Math.Max(1, page ?? 1);
        return new PagedResponse<IndexingVersionResponse>(list.Skip((p - 1) * PageSize).Take(PageSize).Select(ToVersion).ToList(), p, PageSize, list.Count);
    }

    public async Task<Result<PagedResponse<IndexingJobResponse>>> ListJobsAsync(string? status, int? page, CancellationToken cancellationToken)
    {
        if (await RequireAdministratorAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        IQueryable<EmbeddingJob> jobs = db.EmbeddingJobs.AsNoTracking();
        if (Enum.TryParse(status, true, out EmbeddingJobStatus parsed) && Enum.IsDefined(parsed) && !int.TryParse(status, out _))
        {
            jobs = jobs.Where(j => j.Status == parsed);
        }

        int p = Math.Max(1, page ?? 1);
        int total = await jobs.CountAsync(cancellationToken);
        List<EmbeddingJob> items = await jobs.OrderByDescending(j => j.CreatedAtUtc).Skip((p - 1) * PageSize).Take(PageSize).ToListAsync(cancellationToken);
        return new PagedResponse<IndexingJobResponse>(await MapJobsAsync(items, cancellationToken), p, PageSize, total);
    }

    public async Task<Result<IndexingJobResponse>> RequestAsync(Guid versionId, CancellationToken cancellationToken)
    {
        if (await RequireAdministratorAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        if (RequireEnabled() is { } disabled)
        {
            return disabled;
        }

        var target = await (from v in db.DocumentVersions.AsNoTracking()
                            join d in db.Documents.AsNoTracking() on v.DocumentId equals d.Id
                            where v.Id == versionId
                            select new { d.Id, d.Status }).SingleOrDefaultAsync(cancellationToken);
        if (target is null)
        {
            return Errors.NotFound("document version");
        }

        if (target.Status == DocumentStatus.Archived)
        {
            return Errors.Conflict("Archived documents are not indexed. Restore the document first.", ErrorCodes.DocumentArchived);
        }

        var result = await db.ProcessingResults.AsNoTracking().Where(r => r.DocumentVersionId == versionId && r.IsActive)
            .Select(r => new { r.Id, r.Generation, r.ChunkCount, r.DocumentId }).SingleOrDefaultAsync(cancellationToken);
        if (result is null || result.ChunkCount == 0)
        {
            return Errors.Conflict("This version has no processed text to index. Process it first.", ErrorCodes.ProcessingState);
        }

        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        return await CreateAsync(result.DocumentId, versionId, result.Id, result.Generation, result.ChunkCount, EmbeddingJobTrigger.Manual,
            subject.UserId, cancellationToken);
    }

    public async Task<Result<IndexingJobResponse>> RetryAsync(Guid jobId, CancellationToken cancellationToken)
    {
        if (await RequireAdministratorAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        if (RequireEnabled() is { } disabled)
        {
            return disabled;
        }

        EmbeddingJob? job = await db.EmbeddingJobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, cancellationToken);
        if (job is null)
        {
            return Errors.NotFound("indexing job");
        }

        if (job.Status is not (EmbeddingJobStatus.Failed or EmbeddingJobStatus.Cancelled))
        {
            return Errors.Conflict("Only failed or cancelled indexing jobs can be retried.", ErrorCodes.ProcessingState);
        }

        if (!string.Equals(job.EmbeddingSpace, provider.Model.Space, StringComparison.Ordinal))
        {
            return Errors.Conflict("That job targets a different embedding model. Index the version again instead.", ErrorCodes.ProcessingState);
        }

        var result = await db.ProcessingResults.AsNoTracking().Where(r => r.Id == job.ResultId && r.IsActive)
            .Select(r => new { r.ChunkCount }).SingleOrDefaultAsync(cancellationToken);
        if (result is null)
        {
            return Errors.Conflict("The processing result of that job has been replaced. Index the current version instead.", ErrorCodes.ProcessingState);
        }

        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        return await CreateAsync(job.DocumentId, job.DocumentVersionId, job.ResultId, job.Generation, result.ChunkCount, EmbeddingJobTrigger.Retry,
            subject.UserId, cancellationToken);
    }

    public async Task<Result<IndexingJobResponse>> CancelAsync(Guid jobId, CancellationToken cancellationToken)
    {
        if (await RequireAdministratorAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        EmbeddingJob? job;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            job = await queue.LockForUpdateAsync(jobId, cancellationToken);
            if (job is null)
            {
                return Errors.NotFound("indexing job");
            }

            if (!job.IsActive)
            {
                await transaction.RollbackAsync(cancellationToken);
                return Errors.Conflict("Only pending or running indexing jobs can be cancelled.", ErrorCodes.ProcessingState);
            }

            job.Cancel(clock.GetUtcNow());
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        await audit.RecordAsync(AuditActions.IndexingCancelled, AuditOutcome.Success, "Document", job.DocumentId.ToString(), Metadata(job),
            cancellationToken: cancellationToken);
        return (await MapJobsAsync([job], cancellationToken))[0];
    }

    public async Task<Result<IndexingBatchResponse>> BatchAsync(IndexingBatchRequest request, CancellationToken cancellationToken)
    {
        if (await RequireAdministratorAsync(cancellationToken) is { } denied)
        {
            return denied;
        }

        if (RequireEnabled() is { } disabled)
        {
            return disabled;
        }

        int maximum = options.Value.Indexing.BatchMaximumSize;
        if (request.BatchSize < 1 || request.BatchSize > maximum)
        {
            return Errors.Validation($"Choose a batch size between 1 and {maximum}.", nameof(request.BatchSize));
        }

        bool outdated = string.Equals(request.Mode, "outdated", StringComparison.OrdinalIgnoreCase);
        if (!outdated && !string.Equals(request.Mode, "missing", StringComparison.OrdinalIgnoreCase))
        {
            return Errors.Validation("Mode must be 'missing' or 'outdated'.", nameof(request.Mode));
        }

        Func<VersionState, bool> eligible = outdated
            ? s => s.State == IndexStates.Outdated
            : s => s.State is IndexStates.NotIndexed or IndexStates.Failed or IndexStates.Cancelled;
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        List<VersionState> candidates = (await StatesAsync(cancellationToken)).Where(eligible).Take(request.BatchSize).ToList();
        int scheduled = 0;
        foreach (VersionState candidate in candidates)
        {
            Result<IndexingJobResponse> created = await CreateAsync(candidate.DocumentId, candidate.VersionId, candidate.ResultId!.Value,
                candidate.Generation!.Value, candidate.ChunkCount, outdated ? EmbeddingJobTrigger.Reindex : EmbeddingJobTrigger.Batch, subject.UserId,
                cancellationToken, auditEach: false);
            if (created.Succeeded)
            {
                scheduled++;
            }
        }

        int remaining = (await StatesAsync(cancellationToken)).Count(eligible);
        await audit.RecordAsync(AuditActions.IndexingBatchScheduled, AuditOutcome.Success, "Indexing", null, new Dictionary<string, string?>
        {
            ["mode"] = outdated ? "outdated" : "missing",
            ["scheduled"] = scheduled.ToString(CultureInfo.InvariantCulture),
            ["remaining"] = remaining.ToString(CultureInfo.InvariantCulture),
            ["space"] = provider.Model.Space
        }, cancellationToken: cancellationToken);
        return new IndexingBatchResponse(scheduled, remaining, outdated ? "outdated" : "missing");
    }

    // ---- helpers ----

    private async Task<Result<IndexingJobResponse>> CreateAsync(Guid documentId, Guid versionId, Guid resultId, int generation, int chunkCount,
        EmbeddingJobTrigger trigger, Guid requestedBy, CancellationToken cancellationToken, bool auditEach = true)
    {
        EmbeddingJob job = EmbeddingJobs.Create(documentId, versionId, resultId, generation, chunkCount, provider.Model.Space, trigger,
            options.Value.Indexing, requestedBy, clock.GetUtcNow());
        db.EmbeddingJobs.Add(job);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (db.IsUniqueViolation(exception))
        {
            db.ChangeTracker.Clear();
            return Errors.Conflict("This version already has a queued or running indexing job.", ErrorCodes.ProcessingState);
        }

        signal.Notify();
        if (auditEach)
        {
            await audit.RecordAsync(AuditActions.IndexingRequested, AuditOutcome.Success, "Document", documentId.ToString(), Metadata(job),
                cancellationToken: cancellationToken);
        }

        return (await MapJobsAsync([job], cancellationToken))[0];
    }

    private async Task<List<VersionState>> StatesAsync(CancellationToken cancellationToken)
    {
        string space = provider.Model.Space;
        var rows = await (from d in db.Documents.AsNoTracking()
                          where d.Status == DocumentStatus.Active && d.CurrentVersionId != null
                          join v in db.DocumentVersions.AsNoTracking() on d.CurrentVersionId equals v.Id
                          select new
                          {
                              d.Id,
                              d.Title,
                              Category = d.Category!.Name,
                              VersionId = v.Id,
                              v.VersionNumber,
                              Result = db.ProcessingResults.Where(r => r.DocumentVersionId == v.Id && r.IsActive)
                                  .Select(r => new { r.Id, r.Generation, r.ChunkCount, r.DeclaredIdentifier, r.DeclaredVersion, r.DetectedTitle })
                                  .FirstOrDefault()
                          }).ToListAsync(cancellationToken);
        Guid[] resultIds = rows.Where(r => r.Result is not null).Select(r => r.Result!.Id).ToArray();
        Dictionary<Guid, int> embedded = await db.ChunkEmbeddings.Where(e => e.EmbeddingSpace == space && resultIds.Contains(e.ResultId))
            .GroupBy(e => e.ResultId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, cancellationToken);
        Dictionary<Guid, EmbeddingJob> latest = (await db.EmbeddingJobs.AsNoTracking()
                .Where(j => j.EmbeddingSpace == space && resultIds.Contains(j.ResultId)).ToListAsync(cancellationToken))
            .GroupBy(j => j.ResultId).ToDictionary(g => g.Key, g => g.MaxBy(j => j.CreatedAtUtc)!);

        var states = new List<VersionState>(rows.Count);
        foreach (var row in rows)
        {
            if (row.Result is null || row.Result.ChunkCount == 0)
            {
                states.Add(new VersionState(row.Id, row.Title, row.Category, row.VersionId, row.VersionNumber, row.Result?.Id, row.Result?.Generation,
                    row.Result?.ChunkCount ?? 0, 0, null, IndexStates.NotProcessed, false));
                continue;
            }

            int count = embedded.GetValueOrDefault(row.Result.Id);
            EmbeddingJob? job = latest.GetValueOrDefault(row.Result.Id);
            bool stale = job is { Status: EmbeddingJobStatus.Completed } &&
                job.ContextFingerprint != EmbeddingJobs.Fingerprint(row.Title, row.Category, row.VersionNumber, row.Result.DeclaredIdentifier,
                    row.Result.DeclaredVersion, row.Result.DetectedTitle);
            string state = job?.Status switch
            {
                EmbeddingJobStatus.Pending => IndexStates.Pending,
                EmbeddingJobStatus.Running => IndexStates.Running,
                EmbeddingJobStatus.Failed => IndexStates.Failed,
                EmbeddingJobStatus.Cancelled => IndexStates.Cancelled,
                EmbeddingJobStatus.Completed when stale || count != row.Result.ChunkCount => IndexStates.Outdated,
                EmbeddingJobStatus.Completed => IndexStates.Indexed,
                _ => IndexStates.NotIndexed
            };
            states.Add(new VersionState(row.Id, row.Title, row.Category, row.VersionId, row.VersionNumber, row.Result.Id, row.Result.Generation,
                row.Result.ChunkCount, count, job, state, state == IndexStates.Outdated));
        }

        return states;
    }

    private static IndexingVersionResponse ToVersion(VersionState s) =>
        new(s.DocumentId, s.Title, s.CategoryName, s.VersionId, s.VersionNumber, s.Generation, s.ChunkCount, s.Embedded, s.State, s.Outdated,
            s.Latest?.Id, s.Latest?.Status.ToString(), s.ResultId is not null && s.ChunkCount > 0 && s.State is not (IndexStates.Pending or IndexStates.Running));

    private async Task<IReadOnlyList<IndexingJobResponse>> MapJobsAsync(IReadOnlyList<EmbeddingJob> jobs, CancellationToken cancellationToken)
    {
        if (jobs.Count == 0)
        {
            return [];
        }

        Guid[] versionIds = jobs.Select(j => j.DocumentVersionId).Distinct().ToArray();
        var versions = await (from v in db.DocumentVersions.AsNoTracking()
                              join d in db.Documents.AsNoTracking() on v.DocumentId equals d.Id
                              where versionIds.Contains(v.Id)
                              select new { v.Id, v.VersionNumber, d.Title, IsCurrent = d.CurrentVersionId == v.Id }).ToDictionaryAsync(v => v.Id, cancellationToken);
        Guid[] userIds = jobs.Where(j => j.RequestedByUserId is not null).Select(j => j.RequestedByUserId!.Value).Distinct().ToArray();
        Dictionary<Guid, string> names = (await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id))
                .Select(u => new { u.Id, u.FirstName, u.LastName }).ToListAsync(cancellationToken))
            .ToDictionary(u => u.Id, u => $"{u.FirstName} {u.LastName}".Trim());
        return jobs.Select(j =>
        {
            var v = versions.GetValueOrDefault(j.DocumentVersionId);
            return new IndexingJobResponse(j.Id, j.DocumentId, v?.Title ?? "Unknown document", j.DocumentVersionId, v?.VersionNumber ?? 0,
                v?.IsCurrent ?? false, j.Generation, j.EmbeddingSpace, j.Trigger.ToString(), j.Status.ToString(), j.AttemptCount, j.MaximumAttempts,
                j.ChunkCount, j.EmbeddedCount, j.ReusedCount, j.InputTokenCount, j.CreatedAtUtc, j.StartedAtUtc, j.CompletedAtUtc,
                j.StartedAtUtc is { } s && j.CompletedAtUtc is { } c ? Math.Round((c - s).TotalSeconds, 2) : null,
                j.FailureCode?.ToString(), j.SafeFailureMessage,
                j.RequestedByUserId is { } id ? names.GetValueOrDefault(id, "Unknown user") : "System",
                new IndexingJobActions(j.Status is EmbeddingJobStatus.Failed or EmbeddingJobStatus.Cancelled, j.IsActive));
        }).ToList();
    }

    private AppError? RequireEnabled() => options.Value.Enabled
        ? null
        : Errors.Conflict("AI features are disabled in the configuration (Ai:Enabled).", ErrorCodes.ProcessingState);

    private async Task<AppError?> RequireAdministratorAsync(CancellationToken cancellationToken) =>
        (await subjects.ResolveAsync(cancellationToken)).IsAdministrator ? null : Errors.Forbidden();

    private static Dictionary<string, string?> Metadata(EmbeddingJob job) => new()
    {
        ["versionId"] = job.DocumentVersionId.ToString(),
        ["jobId"] = job.Id.ToString(),
        ["generation"] = job.Generation.ToString(CultureInfo.InvariantCulture),
        ["trigger"] = job.Trigger.ToString(),
        ["space"] = job.EmbeddingSpace
    };
}
