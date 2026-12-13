using Microsoft.EntityFrameworkCore;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Domain.Documents;

namespace SecurityPolicy.Application.Documents;

public interface IBookmarkService
{
    Task<PagedResponse<BookmarkResponse>> ListAsync(int? page, int? pageSize, CancellationToken cancellationToken);
    Task<Result> AddAsync(Guid documentId, CancellationToken cancellationToken);
    Task RemoveAsync(Guid documentId, CancellationToken cancellationToken);
}

/// <summary>
/// Personal bookmarks. A bookmark never grants access: adding requires read access now (otherwise 404, like every
/// document path), and listing joins bookmarks with <see cref="DocumentAccessPolicy.FilterReadable"/> and active
/// documents, so revoked, archived or deleted documents disappear from the list without revealing their titles.
/// </summary>
internal sealed class BookmarkService(IApplicationDbContext db, IAccessSubjectResolver subjects, TimeProvider clock) : IBookmarkService
{
    public async Task<PagedResponse<BookmarkResponse>> ListAsync(int? page, int? pageSize, CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        (int p, int size) = Paging.Normalize(page, pageSize);
        var query =
            from b in db.DocumentBookmarks.AsNoTracking()
            join d in DocumentAccessPolicy.FilterReadable(db.Documents.AsNoTracking(), subject) on b.DocumentId equals d.Id
            where b.UserId == subject.UserId && d.Status == DocumentStatus.Active
            select new { b.CreatedAtUtc, d.Id, d.Title, Category = d.Category!.Name, d.Classification, d.PublicationIdentifier, d.UpdatedAtUtc };
        int total = await query.CountAsync(cancellationToken);
        var rows = await query.OrderByDescending(x => x.CreatedAtUtc).ThenBy(x => x.Id).Skip((p - 1) * size).Take(size).ToListAsync(cancellationToken);
        return new PagedResponse<BookmarkResponse>(rows.Select(r => new BookmarkResponse(r.Id, r.Title, r.Category, r.Classification.ToString(),
            r.PublicationIdentifier, r.CreatedAtUtc, r.UpdatedAtUtc)).ToList(), p, size, total);
    }

    public async Task<Result> AddAsync(Guid documentId, CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        bool readable = await DocumentAccessPolicy.FilterReadable(db.Documents.AsNoTracking(), subject)
            .AnyAsync(d => d.Id == documentId && d.Status == DocumentStatus.Active, cancellationToken);
        if (!readable)
        {
            return Errors.NotFound("document");
        }

        if (await db.DocumentBookmarks.AnyAsync(b => b.UserId == subject.UserId && b.DocumentId == documentId, cancellationToken))
        {
            return Result.Success();
        }

        db.DocumentBookmarks.Add(new DocumentBookmark(subject.UserId, documentId, clock.GetUtcNow()));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (db.IsUniqueViolation(exception))
        {
            // A concurrent request saved the same bookmark: the outcome is identical (no duplicates).
        }

        return Result.Success();
    }

    /// <summary>Always succeeds (idempotent; reveals nothing about documents the caller cannot read).</summary>
    public async Task RemoveAsync(Guid documentId, CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        await db.DocumentBookmarks.Where(b => b.UserId == subject.UserId && b.DocumentId == documentId).ExecuteDeleteAsync(cancellationToken);
    }
}
