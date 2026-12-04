using Microsoft.EntityFrameworkCore;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Audit;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Documents;

namespace SecurityPolicy.Application.Documents;

public interface ICategoryService
{
    Task<IReadOnlyList<CategoryResponse>> ListAsync(CancellationToken cancellationToken);
    Task<Result<CategoryResponse>> GetAsync(Guid id, CancellationToken cancellationToken);
    Task<Result<CategoryResponse>> CreateAsync(CategoryRequest request, CancellationToken cancellationToken);
    Task<Result<CategoryResponse>> UpdateAsync(Guid id, CategoryRequest request, CancellationToken cancellationToken);
    Task<Result<CategoryDeletionImpactResponse>> GetDeletionImpactAsync(Guid id, CancellationToken cancellationToken);
    Task<Result<CategoryDeletedResponse>> DeleteAsync(Guid id, DeleteCategoryRequest request, CancellationToken cancellationToken);
}

internal sealed class CategoryService(
    IApplicationDbContext db,
    IAccessSubjectResolver subjects,
    IAuditService audit,
    IDocumentDeletionService deletion,
    TimeProvider clock) : ICategoryService
{
    /// <summary>
    /// Administrators see every category with total counts. Other users see only categories that contain
    /// at least one document they can read, with counts of readable documents only, so counts never
    /// disclose the existence of restricted documents.
    /// </summary>
    public async Task<IReadOnlyList<CategoryResponse>> ListAsync(CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        IQueryable<Document> readable = DocumentAccessPolicy.FilterReadable(db.Documents.AsNoTracking(), subject);
        var counts = await readable.GroupBy(d => d.CategoryId)
            .Select(g => new { CategoryId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.CategoryId, x => x.Count, cancellationToken);

        List<DocumentCategory> categories = await db.DocumentCategories.AsNoTracking()
            .OrderBy(c => c.Name).ToListAsync(cancellationToken);
        return categories
            .Where(c => subject.IsAdministrator || counts.ContainsKey(c.Id))
            .Select(c => ToResponse(c, counts.GetValueOrDefault(c.Id)))
            .ToList();
    }

    public async Task<Result<CategoryResponse>> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        DocumentCategory? category = await db.DocumentCategories.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, cancellationToken);
        if (category is null)
        {
            return Errors.NotFound("category");
        }

        int count = await db.Documents.CountAsync(d => d.CategoryId == id, cancellationToken);
        return ToResponse(category, count);
    }

    public async Task<Result<CategoryResponse>> CreateAsync(CategoryRequest request, CancellationToken cancellationToken)
    {
        DocumentCategory category;
        try
        {
            category = new DocumentCategory(request.Name, request.Description, clock.GetUtcNow());
        }
        catch (ArgumentException exception)
        {
            return Errors.Validation(exception.Message.Split(" (Parameter")[0], exception.ParamName == "description" ? "Description" : "Name");
        }

        if (await db.DocumentCategories.AnyAsync(c => c.NormalizedName == category.NormalizedName, cancellationToken))
        {
            return DuplicateName();
        }

        db.DocumentCategories.Add(category);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (db.IsUniqueViolation(exception))
        {
            return DuplicateName();
        }

        await audit.RecordAsync(AuditActions.CategoryCreated, AuditOutcome.Success, "Category", category.Id.ToString(),
            new Dictionary<string, string?> { ["name"] = category.Name }, cancellationToken: cancellationToken);
        return ToResponse(category, 0);
    }

    public async Task<Result<CategoryResponse>> UpdateAsync(Guid id, CategoryRequest request, CancellationToken cancellationToken)
    {
        DocumentCategory? category = await db.DocumentCategories.SingleOrDefaultAsync(c => c.Id == id, cancellationToken);
        if (category is null)
        {
            return Errors.NotFound("category");
        }

        string previousName = category.Name;
        try
        {
            category.Update(request.Name, request.Description, clock.GetUtcNow());
        }
        catch (ArgumentException exception)
        {
            return Errors.Validation(exception.Message.Split(" (Parameter")[0], exception.ParamName == "description" ? "Description" : "Name");
        }

        if (await db.DocumentCategories.AnyAsync(c => c.Id != id && c.NormalizedName == category.NormalizedName, cancellationToken))
        {
            return DuplicateName();
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (db.IsUniqueViolation(exception))
        {
            return DuplicateName();
        }

        await audit.RecordAsync(AuditActions.CategoryUpdated, AuditOutcome.Success, "Category", category.Id.ToString(),
            new Dictionary<string, string?> { ["previousName"] = previousName, ["name"] = category.Name }, cancellationToken: cancellationToken);
        return await GetAsync(id, cancellationToken);
    }

    /// <summary>
    /// What deleting the category would remove. Deletion is allowed only when every document in the category is archived
    /// (active documents must be archived first) and none of them is being processed or indexed.
    /// </summary>
    public async Task<Result<CategoryDeletionImpactResponse>> GetDeletionImpactAsync(Guid id, CancellationToken cancellationToken)
    {
        AccessSubject subject = await subjects.ResolveAsync(cancellationToken);
        if (!subject.IsAdministrator)
        {
            return Errors.Forbidden();
        }

        DocumentCategory? category = await db.DocumentCategories.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, cancellationToken);
        if (category is null)
        {
            return Errors.NotFound("category");
        }

        var documents = await db.Documents.AsNoTracking().Where(d => d.CategoryId == id)
            .OrderBy(d => d.Title).Select(d => new { d.Id, d.Title, d.Status }).ToListAsync(cancellationToken);
        int active = documents.Count(d => d.Status != DocumentStatus.Archived);
        int versions = 0, answers = 0;
        string? blocked = active > 0
            ? $"{active} document(s) in this category are not archived. Archive them, or move them to another category, first."
            : null;
        foreach (var document in documents.Where(d => d.Status == DocumentStatus.Archived))
        {
            // The impact of each archived document comes from the single permanent-deletion path.
            Result<DocumentDeletionImpactResponse> impact = await deletion.GetImpactAsync(document.Id, cancellationToken);
            if (!impact.Succeeded)
            {
                return impact.Error!;
            }

            versions += impact.Value.Versions;
            answers += impact.Value.AnswersRemoved;
            blocked ??= impact.Value.CanDelete ? null : $"“{document.Title}”: {impact.Value.BlockedReason}";
        }

        return new CategoryDeletionImpactResponse(category.Id, category.Name, blocked is null, blocked, active,
            documents.Count - active, versions, answers, [.. documents.Where(d => d.Status == DocumentStatus.Archived).Select(d => d.Title)]);
    }

    /// <summary>
    /// Deletes the category after permanently deleting its archived documents, one by one, through
    /// <see cref="IDocumentDeletionService"/> (each audited on its own). Requires the exact category name. If a document
    /// cannot be deleted the category is kept, so nothing is left without a category.
    /// </summary>
    public async Task<Result<CategoryDeletedResponse>> DeleteAsync(Guid id, DeleteCategoryRequest request, CancellationToken cancellationToken)
    {
        Result<CategoryDeletionImpactResponse> planned = await GetDeletionImpactAsync(id, cancellationToken);
        if (!planned.Succeeded)
        {
            return planned.Error!;
        }

        CategoryDeletionImpactResponse impact = planned.Value;
        if (!impact.CanDelete)
        {
            return Errors.Conflict(impact.BlockedReason!, ErrorCodes.CategoryNotDeletable);
        }

        if (!string.Equals((request.ConfirmName ?? string.Empty).Trim(), impact.Name.Trim(), StringComparison.Ordinal))
        {
            return Errors.Validation("Type the category name exactly to confirm the deletion.", nameof(request.ConfirmName));
        }

        List<(Guid Id, string Title)> archived = (await db.Documents.AsNoTracking()
            .Where(d => d.CategoryId == id && d.Status == DocumentStatus.Archived)
            .Select(d => new { d.Id, d.Title }).ToListAsync(cancellationToken)).Select(d => (d.Id, d.Title)).ToList();
        int deleted = 0, answers = 0, filesNotDeleted = 0;
        foreach ((Guid documentId, string title) in archived)
        {
            Result<DocumentDeletedResponse> result = await deletion.DeleteAsync(documentId, new DeleteDocumentRequest(title), cancellationToken);
            if (!result.Succeeded)
            {
                return deleted == 0
                    ? result.Error!
                    : Errors.Conflict($"{deleted} archived document(s) were deleted, but “{title}” could not be: {result.Error!.Message} The category was kept.",
                        ErrorCodes.CategoryNotDeletable);
            }

            deleted++;
            answers += result.Value.AnswersRemoved;
            filesNotDeleted += result.Value.FilesNotDeleted;
        }

        // Deleted only if still empty: a document added or restored meanwhile keeps the category (and the foreign key
        // would refuse it anyway).
        int removed = await db.DocumentCategories.Where(c => c.Id == id && !db.Documents.Any(d => d.CategoryId == id))
            .ExecuteDeleteAsync(cancellationToken);
        if (removed == 0)
        {
            return Errors.Conflict("The category is no longer empty (a document was added meanwhile) and was kept.", ErrorCodes.CategoryNotDeletable);
        }

        await audit.RecordAsync(AuditActions.CategoryDeleted, AuditOutcome.Success, "Category", id.ToString(), new Dictionary<string, string?>
        {
            ["name"] = impact.Name,
            ["documentsDeleted"] = deleted.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }, cancellationToken: CancellationToken.None);
        return new CategoryDeletedResponse(id, deleted, answers, filesNotDeleted);
    }

    private static CategoryResponse ToResponse(DocumentCategory category, int count) =>
        new(category.Id, category.Name, category.Description, count, category.CreatedAtUtc, category.UpdatedAtUtc);

    private static AppError DuplicateName() =>
        Errors.Validation(new Dictionary<string, string[]> { ["Name"] = ["A category with this name already exists."] },
            "A category with this name already exists.");
}
