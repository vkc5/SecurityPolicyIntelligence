using Microsoft.EntityFrameworkCore;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Audit;
using SecurityPolicy.Application.Common;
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
}

internal sealed class CategoryService(
    IApplicationDbContext db,
    IAccessSubjectResolver subjects,
    IAuditService audit,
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

    private static CategoryResponse ToResponse(DocumentCategory category, int count) =>
        new(category.Id, category.Name, category.Description, count, category.CreatedAtUtc, category.UpdatedAtUtc);

    private static AppError DuplicateName() =>
        Errors.Validation(new Dictionary<string, string[]> { ["Name"] = ["A category with this name already exists."] },
            "A category with this name already exists.");
}
