using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using SecurityPolicy.Contracts.Administration;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Contracts.Users;
using SecurityPolicy.Domain.Audit;

namespace SecurityPolicy.IntegrationTests.Phase2;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class DocumentTests(PostgresServerFixture postgres) : Phase2Test(postgres)
{
    private const string Pdf = "application/pdf";
    private const string Docx = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    [DockerFact]
    public async Task CategoriesAreUniqueCaseInsensitively()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/v1/categories", new CategoryRequest("Access Control", "Who may access what"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/v1/categories", new CategoryRequest(" access control ", null))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/v1/categories", new CategoryRequest("   ", null))).StatusCode);
    }

    [DockerFact]
    public async Task ValidPdfAndDocxUploadsAreStoredPrivatelyWithChecksums()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        byte[] pdf = SampleFiles.Pdf();
        DocumentDetailsResponse created = await UploadAsync(admin, category, pdf, "Password Policy.pdf", Pdf, "Internal");
        Assert.Equal(1, created.CurrentVersion!.VersionNumber);
        Assert.Equal(Pdf, created.CurrentVersion.ContentType);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(pdf)), created.CurrentVersion.Sha256);

        DocumentDetailsResponse docx = await UploadAsync(admin, category, SampleFiles.Docx(), "Guideline.docx", "application/octet-stream", "Public");
        Assert.Equal(Docx, docx.CurrentVersion!.ContentType);

        // Stored under random identifiers in the private root, never under the original file name.
        string[] stored = Directory.GetFiles(Factory.StorageRoot, "*.bin", SearchOption.AllDirectories);
        Assert.Equal(2, stored.Length);
        Assert.All(stored, path => Assert.Matches("^[0-9a-f]{32}\\.bin$", Path.GetFileName(path)));
        Assert.DoesNotContain(stored, path => path.Contains("wwwroot", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(Directory.GetFiles(Path.Combine(Factory.StorageRoot, ".staging")));
    }

    [DockerTheory]
    [InlineData("notes.pdf", "application/pdf", "text")]
    [InlineData("macro.docx", Docx, "macro")]
    [InlineData("broken.docx", Docx, "nodocument")]
    [InlineData("script.exe", "application/octet-stream", "pdf")]
    [InlineData("disguised.pdf", "text/html", "pdf")]
    public async Task InvalidFilesAreRejectedAndNothingIsStored(string fileName, string contentType, string kind)
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        byte[] content = kind switch
        {
            "text" => "This is plain text pretending to be a PDF document, long enough to pass the size check."u8.ToArray(),
            "macro" => SampleFiles.Docx(macroEnabled: true),
            "nodocument" => SampleFiles.Docx(includeDocument: false),
            _ => SampleFiles.Pdf()
        };

        using HttpResponseMessage response = await admin.PostAsync("/api/v1/documents", SampleFiles.Upload(content, fileName, contentType,
            ("Title", "Invalid"), ("CategoryId", category.ToString()), ("Classification", "Internal")));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(ErrorCodes.InvalidFile, await response.ProblemCodeAsync());
        Assert.Equal(0, await Factory.WithDbAsync(db => db.Documents.CountAsync()));
        Assert.Empty(Directory.GetFiles(Factory.StorageRoot, "*", SearchOption.AllDirectories));
        Assert.True(await Factory.WithDbAsync(db => db.AuditLogs.AnyAsync(a => a.Action == AuditActions.DocumentUploadRejected)));
    }

    [DockerFact]
    public async Task UnsafeFileNamesAreSanitizedForStorageMetadataAndDownloads()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        DocumentDetailsResponse created = await UploadAsync(admin, category, SampleFiles.Pdf(), "..\\..\\evil<script>name|x.pdf", Pdf, "Internal");
        string stored = created.CurrentVersion!.OriginalFileName;
        Assert.DoesNotContain("..", stored, StringComparison.Ordinal);
        Assert.DoesNotContain("\\", stored, StringComparison.Ordinal);
        Assert.DoesNotContain("<", stored, StringComparison.Ordinal);
        Assert.EndsWith(".pdf", stored, StringComparison.Ordinal);

        using HttpResponseMessage download = await admin.GetAsync($"/api/v1/documents/{created.Id}/content");
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition?.DispositionType);
        Assert.DoesNotContain("\"", download.Content.Headers.ContentDisposition?.FileNameStar ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal("nosniff", download.Headers.GetValues("X-Content-Type-Options").Single());
    }

    [DockerFact]
    public async Task VersionsArePreservedAndEachVersionDownloadsItsOwnBytes()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        byte[] v1 = SampleFiles.Pdf("first");
        byte[] v2 = SampleFiles.Pdf("second edition");
        DocumentDetailsResponse created = await UploadAsync(admin, category, v1, "policy.pdf", Pdf, "Internal");
        using HttpResponseMessage upload = await admin.PostAsync($"/api/v1/documents/{created.Id}/versions",
            SampleFiles.Upload(v2, "policy-v2.pdf", Pdf, ("ChangeNote", "Annual review")));
        DocumentDetailsResponse updated = await upload.ReadAsync<DocumentDetailsResponse>();

        Assert.Equal(2, updated.CurrentVersion!.VersionNumber);
        Assert.Equal(2, updated.Versions.Count);
        Assert.Equal("Annual review", updated.CurrentVersion.ChangeNote);
        DocumentVersionResponse first = updated.Versions.Single(v => v.VersionNumber == 1);
        Assert.False(first.IsCurrent);
        Assert.Equal(v1, await (await admin.GetAsync($"/api/v1/documents/{created.Id}/versions/{first.Id}/content")).Content.ReadAsByteArrayAsync());
        Assert.Equal(v2, await (await admin.GetAsync($"/api/v1/documents/{created.Id}/content")).Content.ReadAsByteArrayAsync());
        Assert.True(await Factory.WithDbAsync(db => db.AuditLogs.CountAsync(a => a.Action == AuditActions.DocumentVersionUploaded)) == 2);
    }

    [DockerFact]
    public async Task ArchivedDocumentsDisappearForEmployeesAndCannotBeChanged()
    {
        using HttpClient admin = await Factory.AdminAsync();
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        Guid category = await CategoryAsync(admin);
        DocumentDetailsResponse doc = await UploadAsync(admin, category, SampleFiles.Pdf(), "old.pdf", Pdf, "Internal");
        Assert.Equal(HttpStatusCode.OK, (await employee.GetAsync($"/api/v1/documents/{doc.Id}")).StatusCode);

        DocumentDetailsResponse archived = await (await admin.PostAsync($"/api/v1/documents/{doc.Id}/archive", null)).ReadAsync<DocumentDetailsResponse>();
        Assert.Equal("Archived", archived.Status);
        Assert.Equal(HttpStatusCode.NotFound, (await employee.GetAsync($"/api/v1/documents/{doc.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await employee.GetAsync($"/api/v1/documents/{doc.Id}/content")).StatusCode);
        Assert.Equal(0, (await (await employee.GetAsync("/api/v1/documents")).ReadAsync<PagedResponse<DocumentSummaryResponse>>()).TotalCount);

        using HttpResponseMessage edit = await admin.PutAsJsonAsync($"/api/v1/documents/{doc.Id}", new UpdateDocumentRequest("New", null, category, "Internal"));
        Assert.Equal(ErrorCodes.DocumentArchived, await edit.ProblemCodeAsync());
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/v1/documents/{doc.Id}/versions",
            SampleFiles.Upload(SampleFiles.Pdf(), "x.pdf", Pdf))).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/v1/documents/{doc.Id}/restore", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await employee.GetAsync($"/api/v1/documents/{doc.Id}")).StatusCode);
    }

    [DockerFact]
    public async Task ConfidentialDocumentsAreDeniedByDefaultEverywhere()
    {
        using HttpClient admin = await Factory.AdminAsync();
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        Guid category = await CategoryAsync(admin, "Incident Response");
        DocumentDetailsResponse secret = await UploadAsync(admin, category, SampleFiles.Pdf(), "ir-plan.pdf", Pdf, "Confidential", "Incident playbook");

        // Details, versions, downloads: 404, indistinguishable from a missing document.
        Assert.Equal(HttpStatusCode.NotFound, (await employee.GetAsync($"/api/v1/documents/{secret.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await employee.GetAsync($"/api/v1/documents/{secret.Id}/versions")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await employee.GetAsync($"/api/v1/documents/{secret.Id}/content")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await employee.GetAsync($"/api/v1/documents/{secret.Id}/versions/{secret.CurrentVersion!.Id}/content")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await employee.GetAsync($"/api/v1/documents/{Guid.NewGuid()}")).StatusCode);

        // Search, categories and dashboard counts do not leak its existence.
        Assert.Equal(0, (await (await employee.GetAsync("/api/v1/documents?search=playbook")).ReadAsync<PagedResponse<DocumentSummaryResponse>>()).TotalCount);
        Assert.Empty(await (await employee.GetAsync("/api/v1/categories")).ReadAsync<List<CategoryResponse>>());
        EmployeeDashboardResponse dashboard = await (await employee.GetAsync("/api/v1/dashboard/employee")).ReadAsync<EmployeeDashboardResponse>();
        Assert.Equal(0, dashboard.AccessibleDocuments);
        Assert.Equal(0, dashboard.AvailableCategories);

        Assert.True(await Factory.WithDbAsync(db => db.AuditLogs.AnyAsync(a => a.Action == AuditActions.DocumentAccessDenied && a.EntityId == secret.Id.ToString())));
        // Administrators still see it.
        Assert.Equal(1, (await (await admin.GetAsync("/api/v1/documents?search=playbook")).ReadAsync<PagedResponse<DocumentSummaryResponse>>()).TotalCount);
    }

    [DockerFact]
    public async Task UserAndRoleGrantsControlViewAndDownloadAccess()
    {
        using HttpClient admin = await Factory.AdminAsync();
        var (employeeId, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        var (_, colleague) = await Factory.CreateActiveUserAsync(admin, "colleague@example.test");
        Guid category = await CategoryAsync(admin);
        DocumentDetailsResponse doc = await UploadAsync(admin, category, SampleFiles.Pdf(), "c.pdf", Pdf, "Confidential");

        // View grant: metadata yes, download refused with 403 (the user may know it exists).
        await GrantAsync(admin, doc.Id, "User", employeeId, "View");
        DocumentDetailsResponse viewed = await (await employee.GetAsync($"/api/v1/documents/{doc.Id}")).ReadAsync<DocumentDetailsResponse>();
        Assert.False(viewed.CanDownload);
        Assert.Equal(HttpStatusCode.Forbidden, (await employee.GetAsync($"/api/v1/documents/{doc.Id}/content")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await colleague.GetAsync($"/api/v1/documents/{doc.Id}")).StatusCode);

        // Upgrading to Download allows the file.
        await GrantAsync(admin, doc.Id, "User", employeeId, "Download");
        Assert.Equal(HttpStatusCode.OK, (await employee.GetAsync($"/api/v1/documents/{doc.Id}/content")).StatusCode);

        // A role grant on a Confidential document applies to every member of the role.
        Guid employeeRole = (await (await admin.GetAsync("/api/v1/roles")).ReadAsync<List<RoleResponse>>()).Single(r => r.Name == "Employee").Id;
        DocumentPermissionsResponse permissions = await GrantAsync(admin, doc.Id, "Role", employeeRole, "View");
        Assert.True(permissions.RoleGrantsApply);
        Assert.Equal(HttpStatusCode.OK, (await colleague.GetAsync($"/api/v1/documents/{doc.Id}")).StatusCode);

        // Reclassifying to Restricted disables role grants; the individual grant still works.
        await admin.PutAsJsonAsync($"/api/v1/documents/{doc.Id}", new UpdateDocumentRequest("c", null, category, "Restricted"));
        Assert.Equal(HttpStatusCode.NotFound, (await colleague.GetAsync($"/api/v1/documents/{doc.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await employee.GetAsync($"/api/v1/documents/{doc.Id}/content")).StatusCode);
        using HttpResponseMessage roleOnRestricted = await admin.PostAsJsonAsync($"/api/v1/documents/{doc.Id}/permissions",
            new GrantPermissionRequest("Role", employeeRole, "Download"));
        Assert.Equal(HttpStatusCode.BadRequest, roleOnRestricted.StatusCode);

        // Revoking removes access again.
        DocumentPermissionsResponse current = await (await admin.GetAsync($"/api/v1/documents/{doc.Id}/permissions")).ReadAsync<DocumentPermissionsResponse>();
        Guid userGrant = current.Grants.Single(g => g.PrincipalType == "User").Id;
        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"/api/v1/documents/{doc.Id}/permissions/{userGrant}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await employee.GetAsync($"/api/v1/documents/{doc.Id}")).StatusCode);
        Assert.True(await Factory.WithDbAsync(db => db.AuditLogs.AnyAsync(a => a.Action == AuditActions.PermissionRevoked)));

        // Employees cannot manage permissions themselves.
        Assert.Equal(HttpStatusCode.Forbidden, (await employee.PostAsJsonAsync($"/api/v1/documents/{doc.Id}/permissions",
            new GrantPermissionRequest("User", employeeId, "Download"))).StatusCode);
    }

    [DockerFact]
    public async Task ListingIsPermissionFilteredSearchableSortableAndPaged()
    {
        using HttpClient admin = await Factory.AdminAsync();
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        Guid policies = await CategoryAsync(admin, "Policies");
        Guid procedures = await CategoryAsync(admin, "Procedures");
        await UploadAsync(admin, policies, SampleFiles.Pdf(), "a.pdf", Pdf, "Internal", "Acceptable Use Policy");
        await UploadAsync(admin, policies, SampleFiles.Pdf(), "b.pdf", Pdf, "Public", "Backup Policy");
        await UploadAsync(admin, procedures, SampleFiles.Pdf(), "c.pdf", Pdf, "Restricted", "Crypto Key Procedure");

        var all = await (await employee.GetAsync("/api/v1/documents?sort=title&direction=asc")).ReadAsync<PagedResponse<DocumentSummaryResponse>>();
        Assert.Equal(new[] { "Acceptable Use Policy", "Backup Policy" }, all.Items.Select(i => i.Title).ToArray());
        var paged = await (await employee.GetAsync("/api/v1/documents?pageSize=1&page=2&sort=title")).ReadAsync<PagedResponse<DocumentSummaryResponse>>();
        Assert.Equal(2, paged.TotalCount);
        Assert.Single(paged.Items);
        var filtered = await (await employee.GetAsync($"/api/v1/documents?categoryId={procedures}")).ReadAsync<PagedResponse<DocumentSummaryResponse>>();
        Assert.Equal(0, filtered.TotalCount);

        var categories = await (await employee.GetAsync("/api/v1/categories")).ReadAsync<List<CategoryResponse>>();
        Assert.Equal("Policies", Assert.Single(categories).Name);
        Assert.Equal(2, categories[0].DocumentCount);
        AdminDashboardResponse adminDashboard = await (await admin.GetAsync("/api/v1/dashboard/administrator")).ReadAsync<AdminDashboardResponse>();
        Assert.Equal(3, adminDashboard.TotalDocuments);
        Assert.Equal(2, adminDashboard.TotalUsers);
    }

    [DockerFact]
    public async Task TamperedStoredFilesFailTheIntegrityCheck()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        DocumentDetailsResponse doc = await UploadAsync(admin, category, SampleFiles.Pdf(), "p.pdf", Pdf, "Internal");
        string file = Directory.GetFiles(Factory.StorageRoot, "*.bin", SearchOption.AllDirectories).Single();
        await File.AppendAllTextAsync(file, "tampered");

        using HttpResponseMessage response = await admin.GetAsync($"/api/v1/documents/{doc.Id}/content");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.True(await Factory.WithDbAsync(db => db.AuditLogs.AnyAsync(a =>
            a.Action == AuditActions.DocumentDownloaded && a.Outcome == AuditOutcome.Failure)));
    }

    [DockerFact]
    public async Task VersionIdsFromAnotherDocumentAreNotServed()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        DocumentDetailsResponse a = await UploadAsync(admin, category, SampleFiles.Pdf("a"), "a.pdf", Pdf, "Internal");
        DocumentDetailsResponse b = await UploadAsync(admin, category, SampleFiles.Pdf("b"), "b.pdf", Pdf, "Confidential");
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/v1/documents/{a.Id}/versions/{b.CurrentVersion!.Id}/content")).StatusCode);
    }

    private static async Task<Guid> CategoryAsync(HttpClient admin, string name = "Security Policies")
    {
        using HttpResponseMessage response = await admin.PostAsJsonAsync("/api/v1/categories", new CategoryRequest(name, "Fictional test category"));
        return (await response.ReadAsync<CategoryResponse>()).Id;
    }

    private static async Task<DocumentDetailsResponse> UploadAsync(HttpClient admin, Guid category, byte[] content, string fileName,
        string contentType, string classification, string title = "Fictional policy")
    {
        using HttpResponseMessage response = await admin.PostAsync("/api/v1/documents", SampleFiles.Upload(content, fileName, contentType,
            ("Title", title), ("Description", "Fictional document for automated tests"), ("CategoryId", category.ToString()),
            ("Classification", classification), ("ChangeNote", "Initial")));
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await response.ReadAsync<DocumentDetailsResponse>();
    }

    private static async Task<DocumentPermissionsResponse> GrantAsync(HttpClient admin, Guid documentId, string type, Guid principal, string level)
    {
        using HttpResponseMessage response = await admin.PostAsJsonAsync($"/api/v1/documents/{documentId}/permissions",
            new GrantPermissionRequest(type, principal, level));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.ReadAsync<DocumentPermissionsResponse>();
    }
}

[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class UploadLimitTests(PostgresServerFixture postgres) : Phase2Test(postgres)
{
    protected override void Configure(IWebHostBuilder builder) => builder.UseSetting("Documents:MaxUploadBytes", "4096");

    [DockerFact]
    public async Task OversizedUploadsAreRejectedWith413()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = (await (await admin.PostAsJsonAsync("/api/v1/categories", new CategoryRequest("Limits", null))).ReadAsync<CategoryResponse>()).Id;
        using HttpResponseMessage response = await admin.PostAsync("/api/v1/documents", SampleFiles.Upload(SampleFiles.Pdf(padTo: 6000), "big.pdf", "application/pdf",
            ("Title", "Big"), ("CategoryId", category.ToString()), ("Classification", "Internal")));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(ErrorCodes.FileTooLarge, await response.ProblemCodeAsync());
        Assert.Empty(Directory.GetFiles(Factory.StorageRoot, "*", SearchOption.AllDirectories));
    }
}
