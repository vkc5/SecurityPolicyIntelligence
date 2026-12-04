using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.IntegrationTests.Phase2;

namespace SecurityPolicy.IntegrationTests.Phase4;

/// <summary>
/// Category deletion (owner decision 2026-12-04): administrators only, typed name confirmation, allowed only when every
/// document in the category is archived; those archived documents are permanently deleted through the single document
/// deletion path (each audited), then the category.
/// </summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class CategoryDeletionTests(PostgresServerFixture postgres) : Phase4TestBase(postgres)
{
    private static Task<HttpResponseMessage> DeleteAsync(HttpClient client, Guid id, string confirm) =>
        client.PostAsJsonAsync($"/api/v1/categories/{id}/delete", new DeleteCategoryRequest(confirm));

    private static async Task<CategoryDeletionImpactResponse> ImpactAsync(HttpClient client, Guid id) =>
        await (await client.GetAsync($"/api/v1/categories/{id}/deletion-impact")).ReadAsync<CategoryDeletionImpactResponse>();

    private async Task<Guid> NamedCategoryAsync(HttpClient admin, string name)
    {
        HttpResponseMessage response = await admin.PostAsJsonAsync("/api/v1/categories", new CategoryRequest(name, null));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.ReadAsync<CategoryResponse>()).Id;
    }

    [DockerFact]
    public async Task ActiveDocumentsBlockDeletionAndArchivedOnesAreDeletedWithTheCategory()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await NamedCategoryAsync(admin, "Fictional Facilities");
        DocumentDetailsResponse first = await IndexedPolicyAsync(admin, category, "Fictional Visitor Policy", "Internal", "Visitors must wear a badge at all times.");
        DocumentDetailsResponse second = await IndexedPolicyAsync(admin, category, "Fictional Parking Policy", "Restricted", "Parking permits are renewed every year.");
        Guid other = await NamedCategoryAsync(admin, "Fictional Other");
        DocumentDetailsResponse untouched = await IndexedPolicyAsync(admin, other, "Fictional Desk Policy", "Internal", "Desks must be cleared every day.");

        // Active documents block the deletion; nothing is removed.
        CategoryDeletionImpactResponse blocked = await ImpactAsync(admin, category);
        Assert.False(blocked.CanDelete);
        Assert.Equal(2, blocked.ActiveDocuments);
        Assert.Contains("archive", blocked.BlockedReason!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.Conflict, (await DeleteAsync(admin, category, "Fictional Facilities")).StatusCode);

        // One archived, one active: still blocked, and the archived one is not deleted either.
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/v1/documents/{first.Id}/archive", null)).StatusCode);
        Assert.False((await ImpactAsync(admin, category)).CanDelete);
        Assert.Equal(HttpStatusCode.Conflict, (await DeleteAsync(admin, category, "Fictional Facilities")).StatusCode);
        Assert.Equal(2, await Factory.WithDbAsync(db => db.Documents.CountAsync(d => d.CategoryId == category)));

        // All archived: allowed, but only with the exact name.
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/v1/documents/{second.Id}/archive", null)).StatusCode);
        CategoryDeletionImpactResponse allowed = await ImpactAsync(admin, category);
        Assert.True(allowed.CanDelete);
        Assert.Equal(2, allowed.ArchivedDocuments);
        Assert.Equal(["Fictional Parking Policy", "Fictional Visitor Policy"], allowed.ArchivedDocumentTitles);
        Assert.Equal(HttpStatusCode.BadRequest, (await DeleteAsync(admin, category, "fictional facilities")).StatusCode);
        Assert.Equal(2, await Factory.WithDbAsync(db => db.Documents.CountAsync(d => d.CategoryId == category)));

        string[] filesBefore = Directory.GetFiles(Factory.StorageRoot, "*", SearchOption.AllDirectories);
        HttpResponseMessage response = await DeleteAsync(admin, category, "Fictional Facilities");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        CategoryDeletedResponse deleted = await response.ReadAsync<CategoryDeletedResponse>();
        Assert.Equal(2, deleted.DocumentsDeleted);
        Assert.Equal(0, deleted.FilesNotDeleted);

        await Factory.WithDbAsync(async db =>
        {
            Assert.False(await db.DocumentCategories.AnyAsync(c => c.Id == category));
            Assert.False(await db.Documents.AnyAsync(d => d.Id == first.Id || d.Id == second.Id));
            Assert.False(await db.DocumentChunks.AnyAsync(c => c.DocumentId == first.Id || c.DocumentId == second.Id));
            Assert.False(await db.ChunkEmbeddings.AnyAsync(e => e.DocumentId == first.Id || e.DocumentId == second.Id));
            Assert.True(await db.Documents.AnyAsync(d => d.Id == untouched.Id)); // other categories are unaffected
            Assert.Equal(2, await db.AuditLogs.CountAsync(a => a.Action == AuditActions.DocumentDeleted));
            AuditLog audit = await db.AuditLogs.SingleAsync(a => a.Action == AuditActions.CategoryDeleted);
            Assert.Equal(category.ToString(), audit.EntityId);
            return 0;
        });
        Assert.Equal(filesBefore.Length - 2, Directory.GetFiles(Factory.StorageRoot, "*", SearchOption.AllDirectories).Length);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/v1/categories/{category}")).StatusCode);
    }

    [DockerFact]
    public async Task EmptyCategoriesCanBeDeletedAndOnlyByAdministrators()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await NamedCategoryAsync(admin, "Fictional Empty");
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        Assert.Equal(HttpStatusCode.Forbidden, (await employee.GetAsync($"/api/v1/categories/{category}/deletion-impact")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await DeleteAsync(employee, category, "Fictional Empty")).StatusCode);

        CategoryDeletionImpactResponse impact = await ImpactAsync(admin, category);
        Assert.True(impact.CanDelete);
        Assert.Equal(0, impact.ActiveDocuments + impact.ArchivedDocuments);
        Assert.Equal(HttpStatusCode.OK, (await DeleteAsync(admin, category, "Fictional Empty")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ImpactAsync404(admin, category)));
        Assert.Equal(HttpStatusCode.NotFound, (await DeleteAsync(admin, Guid.NewGuid(), "x")).StatusCode);
    }

    private static async Task<HttpStatusCode> ImpactAsync404(HttpClient client, Guid id) =>
        (await client.GetAsync($"/api/v1/categories/{id}/deletion-impact")).StatusCode;
}
