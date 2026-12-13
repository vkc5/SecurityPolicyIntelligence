using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SecurityPolicy.Contracts.Administration;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Contracts.Notifications;
using SecurityPolicy.Contracts.Search;
using SecurityPolicy.IntegrationTests.Phase2;
using SecurityPolicy.IntegrationTests.Phase4;
using static SecurityPolicy.Tests.Shared.TestDocuments;

namespace SecurityPolicy.IntegrationTests.Phase5;

/// <summary>
/// Bookmarks, notifications, version comparison, advanced search and dashboards: every feature applies the same
/// document access rules as the document library (unreadable = not found, never counted). Fictional documents only.
/// </summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class FeatureTests(PostgresServerFixture postgres) : Phase4TestBase(postgres)
{
    private static async Task GrantAsync(HttpClient admin, Guid documentId, Guid userId, string level)
    {
        using HttpResponseMessage grant = await admin.PostAsJsonAsync($"/api/v1/documents/{documentId}/permissions",
            new GrantPermissionRequest("User", userId, level));
        Assert.Equal(HttpStatusCode.OK, grant.StatusCode);
    }

    [DockerFact]
    public async Task BookmarksNeverRevealOrGrantAccess()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        var (_, other) = await Factory.CreateActiveUserAsync(admin, "other@example.test");
        DocumentDetailsResponse open = await UploadAsync(admin, category, PolicyDocx("Visitors"), "visitors.docx", Docx, "Internal", "Fictional Visitor Rules");
        DocumentDetailsResponse secret = await UploadAsync(admin, category, PolicyDocx("Board"), "board.docx", Docx, "Restricted", "Fictional Board Minutes");

        Assert.Equal(HttpStatusCode.NoContent, (await employee.PutAsync($"/api/v1/documents/{open.Id}/bookmark", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await employee.PutAsync($"/api/v1/documents/{open.Id}/bookmark", null)).StatusCode); // idempotent
        Assert.Equal(HttpStatusCode.NotFound, (await employee.PutAsync($"/api/v1/documents/{secret.Id}/bookmark", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await employee.PutAsync($"/api/v1/documents/{Guid.NewGuid()}/bookmark", null)).StatusCode);

        PagedResponse<BookmarkResponse> mine = await (await employee.GetAsync("/api/v1/bookmarks")).ReadAsync<PagedResponse<BookmarkResponse>>();
        Assert.Equal(open.Id, Assert.Single(mine.Items).DocumentId);
        Assert.True((await (await employee.GetAsync($"/api/v1/documents/{open.Id}")).ReadAsync<DocumentDetailsResponse>()).IsBookmarked);
        Assert.Empty((await (await other.GetAsync("/api/v1/bookmarks")).ReadAsync<PagedResponse<BookmarkResponse>>()).Items);
        Assert.Equal(HttpStatusCode.NoContent, (await other.DeleteAsync($"/api/v1/documents/{open.Id}/bookmark")).StatusCode); // no effect on others
        Assert.Single((await (await employee.GetAsync("/api/v1/bookmarks")).ReadAsync<PagedResponse<BookmarkResponse>>()).Items);

        // Archived documents disappear from bookmarks (and come back on restore); the row is kept.
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/v1/documents/{open.Id}/archive", null)).StatusCode);
        PagedResponse<BookmarkResponse> afterArchive = await (await employee.GetAsync("/api/v1/bookmarks")).ReadAsync<PagedResponse<BookmarkResponse>>();
        Assert.Empty(afterArchive.Items);
        Assert.Equal(0, afterArchive.TotalCount);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/v1/documents/{open.Id}/restore", null)).StatusCode);
        Assert.Single((await (await employee.GetAsync("/api/v1/bookmarks")).ReadAsync<PagedResponse<BookmarkResponse>>()).Items);

        EmployeeDashboardResponse dashboard = await (await employee.GetAsync("/api/v1/dashboard/employee")).ReadAsync<EmployeeDashboardResponse>();
        Assert.Equal(1, dashboard.Details!.BookmarkCount);
        Assert.DoesNotContain(dashboard.Details.RecentlyUpdated, d => d.Id == secret.Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await employee.GetAsync("/api/v1/dashboard/administrator")).StatusCode);
        AdminDashboardResponse adminDashboard = await (await admin.GetAsync("/api/v1/dashboard/administrator")).ReadAsync<AdminDashboardResponse>();
        Assert.Equal(1, adminDashboard.Details!.RestrictedDocuments);
        Assert.Equal(2, adminDashboard.Details.Employees);
    }

    [DockerFact]
    public async Task NotificationsReachOnlyReadersAreAggregatedAndReauthorizedOnOpen()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        var (employeeId, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");

        await UploadAsync(admin, category, PolicyDocx("One"), "one.docx", Docx, "Internal", "Fictional Policy One");
        await UploadAsync(admin, category, PolicyDocx("Two"), "two.docx", Docx, "Internal", "Fictional Policy Two");
        DocumentDetailsResponse secret = await UploadAsync(admin, category, PolicyDocx("Three"), "three.docx", Docx, "Restricted", "Fictional Restricted Plan");

        NotificationListResponse list = await (await employee.GetAsync("/api/v1/notifications")).ReadAsync<NotificationListResponse>();
        NotificationResponse added = Assert.Single(list.Items, n => n.Type == "DocumentAdded");
        Assert.Equal(2, added.Count); // two readable uploads aggregated; the restricted one is not counted
        Assert.Null(added.DocumentId); // aggregate of different documents has no single target
        Assert.DoesNotContain("Restricted Plan", await (await employee.GetAsync("/api/v1/notifications")).Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.DoesNotContain((await (await admin.GetAsync("/api/v1/notifications")).ReadAsync<NotificationListResponse>()).Items,
            n => n.Category == "Documents"); // the actor is not notified of their own uploads

        await GrantAsync(admin, secret.Id, employeeId, "View");
        NotificationResponse access = Assert.Single((await (await employee.GetAsync("/api/v1/notifications")).ReadAsync<NotificationListResponse>()).Items,
            n => n.Type == "DocumentAccessGranted");
        Assert.Equal("Fictional Restricted Plan", access.DocumentTitle);

        // Access removed → the notification is not found any more (re-validated on every read).
        DocumentPermissionsResponse permissions = await (await admin.GetAsync($"/api/v1/documents/{secret.Id}/permissions")).ReadAsync<DocumentPermissionsResponse>();
        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"/api/v1/documents/{secret.Id}/permissions/{permissions.Grants[0].Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await employee.PostAsync($"/api/v1/notifications/{access.Id}/open", null)).StatusCode);
        Assert.DoesNotContain((await (await employee.GetAsync("/api/v1/notifications")).ReadAsync<NotificationListResponse>()).Items, n => n.Id == access.Id);

        // Another user's notification id is not found either (no IDOR).
        var (_, other) = await Factory.CreateActiveUserAsync(admin, "other@example.test");
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsync($"/api/v1/notifications/{added.Id}/open", null)).StatusCode);

        NotificationResponse opened = await (await employee.PostAsync($"/api/v1/notifications/{added.Id}/open", null)).ReadAsync<NotificationResponse>();
        Assert.True(opened.IsRead);
        Assert.Equal(0, (await (await employee.GetAsync("/api/v1/notifications/unread-count")).ReadAsync<UnreadCountResponse>()).UnreadCount);
    }

    [DockerFact]
    public async Task PreferencesKeepSecurityInAppAndHideOperationsFromEmployees()
    {
        using HttpClient admin = await Factory.AdminAsync();
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");

        NotificationPreferencesResponse mine = await (await employee.GetAsync("/api/v1/notifications/preferences")).ReadAsync<NotificationPreferencesResponse>();
        Assert.DoesNotContain(mine.Preferences, p => p.Category == "Operations");
        Assert.Contains((await (await admin.GetAsync("/api/v1/notifications/preferences")).ReadAsync<NotificationPreferencesResponse>()).Preferences,
            p => p.Category == "Operations");

        Assert.Equal(HttpStatusCode.BadRequest, (await employee.PutAsJsonAsync("/api/v1/notifications/preferences",
            new UpdateNotificationPreferencesRequest([new NotificationPreferenceUpdate("Operations", true, true)]))).StatusCode);
        NotificationPreferencesResponse updated = await (await employee.PutAsJsonAsync("/api/v1/notifications/preferences",
            new UpdateNotificationPreferencesRequest([new("Security", false, false), new("Documents", false, false)]))).ReadAsync<NotificationPreferencesResponse>();
        Assert.True(updated.Preferences.Single(p => p.Category == "Security").InApp);
        Assert.False(updated.Preferences.Single(p => p.Category == "Documents").InApp);

        // Documents switched off: a new readable upload creates no notification for this user.
        Guid category = await CategoryAsync(admin);
        await UploadAsync(admin, category, PolicyDocx("Quiet"), "quiet.docx", Docx, "Internal", "Fictional Quiet Policy");
        Assert.DoesNotContain((await (await employee.GetAsync("/api/v1/notifications")).ReadAsync<NotificationListResponse>()).Items, n => n.Category == "Documents");
    }

    [DockerFact]
    public async Task ComparisonRequiresDownloadAccessAndShowsDeterministicChanges()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        var (employeeId, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        DocumentDetailsResponse document = await UploadAsync(admin, category,
            Policy("Fictional Password Standard", "Passwords must be at least 12 characters long.", "Passwords are never shared."),
            "pw1.docx", Docx, "Restricted", "Fictional Password Standard");
        Guid v1 = document.CurrentVersion!.Id;
        await WaitForTerminalAsync(v1);
        DocumentDetailsResponse updated = await UploadVersionAsync(admin, document.Id,
            Policy("Fictional Password Standard", "Passwords must be at least 14 characters long.", "Passwords are never shared.", "Passkeys are allowed."),
            "pw2.docx", Docx);
        Guid v2 = updated.CurrentVersion!.Id;
        await WaitForTerminalAsync(v2);
        string url = $"/api/v1/documents/{document.Id}/compare?from={v1}&to={v2}";

        using (HttpResponseMessage ok = await admin.GetAsync(url))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            VersionComparisonResponse comparison = await ok.ReadAsync<VersionComparisonResponse>();
            Assert.True(comparison.Comparable);
            Assert.False(comparison.Identical);
            Assert.True(comparison.Statistics!.Modified >= 1);
            Assert.True(comparison.Statistics.Added >= 1);
            ComparisonRowResponse modified = comparison.Rows.First(r => r.Kind == "Modified");
            Assert.Contains(modified.Segments!, s => s.Kind == "Removed" && s.Text.Contains("12"));
            Assert.Contains(modified.Segments!, s => s.Kind == "Added" && s.Text.Contains("14"));
            VersionComparisonResponse changesOnly = await (await admin.GetAsync(url + "&changesOnly=true")).ReadAsync<VersionComparisonResponse>();
            Assert.DoesNotContain(changesOnly.Rows, r => r.Kind == "Unchanged");
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync($"/api/v1/documents/{document.Id}/compare?from={v1}&to={v1}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/v1/documents/{document.Id}/compare?from={v1}&to={Guid.NewGuid()}")).StatusCode);

        // No access, or view-only access: not found (same as a missing document); the summary is refused the same way.
        Assert.Equal(HttpStatusCode.NotFound, (await employee.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await employee.PostAsync($"/api/v1/documents/{document.Id}/compare/summary?from={v1}&to={v2}", null)).StatusCode);
        await GrantAsync(admin, document.Id, employeeId, "View");
        Assert.Equal(HttpStatusCode.NotFound, (await employee.GetAsync(url)).StatusCode);
        await GrantAsync(admin, document.Id, employeeId, "Download");
        Assert.Equal(HttpStatusCode.OK, (await employee.GetAsync(url)).StatusCode);

        // A version of another document cannot be compared through this document.
        DocumentDetailsResponse unrelated = await UploadAsync(admin, category, PolicyDocx("Other"), "other.docx", Docx, "Internal", "Fictional Other");
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/v1/documents/{document.Id}/compare?from={v1}&to={unrelated.CurrentVersion!.Id}")).StatusCode);

        // Archived: employees lose access; historical versions are still not retrievable by the assistant.
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/v1/documents/{document.Id}/archive", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await employee.GetAsync(url)).StatusCode);
    }

    [DockerFact]
    public async Task SearchAppliesPermissionsBeforeResultsAndCounts()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        await IndexedPolicyAsync(admin, category, "Fictional Zephyrine Handling", "Internal", "Zephyrine samples must be stored in a locked cabinet.");
        await IndexedPolicyAsync(admin, category, "Fictional Zephyrine Board Plan", "Restricted", "The board approved zephyrine budget codename QUARTZ.");

        SearchResponse forEmployee = await (await employee.GetAsync("/api/v1/search?q=zephyrine&mode=keyword")).ReadAsync<SearchResponse>();
        Assert.Equal(1, forEmployee.TotalCount);
        SearchResultResponse hit = Assert.Single(forEmployee.Items);
        Assert.Equal("Fictional Zephyrine Handling", hit.Title);
        Assert.Null(hit.ProcessingStatus);
        Assert.NotNull(hit.Snippet);
        Assert.NotEmpty(hit.Snippet!.Highlights);
        string raw = await (await employee.GetAsync("/api/v1/search?q=zephyrine&mode=hybrid")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("QUARTZ", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("Board Plan", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("\"score\"", raw, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(0, (await (await employee.GetAsync("/api/v1/search?q=QUARTZ&mode=keyword")).ReadAsync<SearchResponse>()).TotalCount);
        Assert.Equal(HttpStatusCode.BadRequest, (await employee.GetAsync("/api/v1/search?q=zephyrine&processing=failed")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await employee.GetAsync("/api/v1/search?q=zephyrine&mode=magic")).StatusCode);

        SearchResponse forAdmin = await (await admin.GetAsync("/api/v1/search?q=zephyrine&mode=keyword&processing=processed")).ReadAsync<SearchResponse>();
        Assert.Equal(2, forAdmin.TotalCount);
        Assert.All(forAdmin.Items, i => Assert.Equal("Processed", i.ProcessingStatus));
        SearchResponse semantic = await (await employee.GetAsync("/api/v1/search?q=locked%20cabinet&mode=semantic")).ReadAsync<SearchResponse>();
        Assert.DoesNotContain(semantic.Items, i => i.Title.Contains("Board", StringComparison.Ordinal));
    }

    [DockerFact]
    public async Task SearchFiltersPagingSortingAndValidationWork()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid north = await CategoryAsync(admin, "Kestrel North");
        Guid south = await CategoryAsync(admin, "Kestrel South");
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "searcher@example.test");
        await IndexedPolicyAsync(admin, north, "Fictional Kestrel Handling", "Internal", "Kestrel samples are kept in the north vault.");
        await IndexedPolicyAsync(admin, south, "Fictional Kestrel Transport", "Internal", "Kestrel transport requires two escorts.");
        await IndexedPolicyAsync(admin, north, "Fictional Kestrel Board Notes", "Restricted", "Kestrel codename OSPREY was approved.");
        DocumentDetailsResponse pdf = await UploadAsync(admin, north, PolicyPdf("Kestrel"), "kestrel.pdf", Pdf, "Internal", "Fictional Kestrel Passwords");
        await WaitForIndexedAsync(pdf.CurrentVersion!.Id);

        async Task<SearchResponse> As(HttpClient client, string query)
        {
            using HttpResponseMessage response = await client.GetAsync("/api/v1/search?" + query);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{query} returned {(int)response.StatusCode}");
            return await response.ReadAsync<SearchResponse>();
        }

        async Task<HttpStatusCode> Status(string query) => (await employee.GetAsync("/api/v1/search?" + query)).StatusCode;

        // All three modes find the three readable documents and never the restricted one.
        foreach (string mode in new[] { "keyword", "hybrid", "semantic" })
        {
            SearchResponse all = await As(employee, $"q=kestrel&mode={mode}&pageSize=100");
            Assert.DoesNotContain(all.Items, i => i.Title.Contains("Board", StringComparison.Ordinal));
            if (mode != "semantic")
            {
                Assert.Equal(3, all.TotalCount);
            }
        }

        // Snippet highlights point at the search word.
        SearchResponse keyword = await As(employee, "q=escorts&mode=keyword");
        SearchResultResponse transport = Assert.Single(keyword.Items);
        Assert.Contains(transport.Snippet!.Highlights, h => transport.Snippet.Text.Substring(h.Start, h.Length).StartsWith("escort", StringComparison.OrdinalIgnoreCase));

        // Filters.
        Assert.Equal("Fictional Kestrel Transport", Assert.Single((await As(employee, $"q=kestrel&mode=keyword&categoryId={south}")).Items).Title);
        Assert.Equal("Fictional Kestrel Passwords", Assert.Single((await As(employee, $"q=kestrel&mode=keyword&categoryId={north}&format=pdf")).Items).Title);
        Assert.Equal(1, (await As(employee, $"q=kestrel&mode=keyword&categoryId={north}&format=docx")).TotalCount);
        Assert.Equal(0, (await As(employee, $"categoryId={north}&language=ar")).TotalCount);
        Assert.Equal(2, (await As(employee, $"categoryId={north}&language=en")).TotalCount);
        string yesterday = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(-1).ToString("O"));
        Assert.Equal(0, (await As(employee, $"q=kestrel&mode=keyword&updatedTo={yesterday}")).TotalCount);
        Assert.Equal(3, (await As(employee, $"q=kestrel&mode=keyword&updatedFrom={yesterday}")).TotalCount);
        Assert.Equal(0, (await As(employee, "q=kestrel&mode=keyword&identifier=ZZ-404")).TotalCount);

        // Browsing without search words uses the filters only, and the restricted document is not counted.
        SearchResponse browse = await As(employee, $"categoryId={north}");
        Assert.Equal("filters", browse.ModeUsed);
        Assert.Equal(2, browse.TotalCount);
        Assert.Equal(3, (await As(admin, $"categoryId={north}")).TotalCount);

        // Any search word matches; the document whose title matches ranks first.
        SearchResultResponse byTitle = (await As(employee, "q=Kestrel%20Handling&mode=keyword")).Items[0];
        Assert.Equal("Fictional Kestrel Handling", byTitle.Title);
        Assert.Contains("metadata", byTitle.MatchedOn, StringComparison.Ordinal);

        // Paging and sorting.
        SearchResponse first = await As(employee, "q=kestrel&mode=keyword&pageSize=2&page=1&sort=title");
        SearchResponse second = await As(employee, "q=kestrel&mode=keyword&pageSize=2&page=2&sort=title");
        Assert.Equal((2, 1, 3, 2), (first.Items.Count, second.Items.Count, first.TotalCount, first.TotalPages));
        string[] titles = [.. first.Items.Concat(second.Items).Select(i => i.Title)];
        Assert.Equal(["Fictional Kestrel Handling", "Fictional Kestrel Passwords", "Fictional Kestrel Transport"], titles);
        Assert.Empty((await As(employee, "q=kestrel&mode=keyword&pageSize=2&page=9")).Items);

        // Invalid input is rejected, odd input is handled safely.
        Assert.Equal(HttpStatusCode.BadRequest, await Status("q=" + new string('k', 301)));
        Assert.Equal(HttpStatusCode.BadRequest, await Status($"q=kestrel&updatedFrom={Uri.EscapeDataString(DateTimeOffset.UtcNow.ToString("O"))}&updatedTo={yesterday}"));
        Assert.Equal(HttpStatusCode.BadRequest, await Status("q=kestrel&format=exe"));
        Assert.Equal(HttpStatusCode.BadRequest, await Status("q=kestrel&language=fr"));
        foreach (string odd in new[] { "kestrel' OR 1=1 --", "%", "_", "\\", "<script>alert(1)</script>", "كلمة المرور", "osprey" })
        {
            SearchResponse result = await As(employee, "mode=hybrid&q=" + Uri.EscapeDataString(odd));
            Assert.DoesNotContain(result.Items, i => i.Title.Contains("Board", StringComparison.Ordinal));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await Factory.Client().GetAsync("/api/v1/search?q=kestrel")).StatusCode);
    }

    [DockerFact]
    public async Task OrdinaryRequestBodiesAreLimitedButUploadsKeepTheirLimit()
    {
        using HttpClient admin = await Factory.AdminAsync();
        // An endpoint without length validation: unknown JSON properties are ignored, so only the body limit can reject this.
        string padding = new string('x', 2 * 1024 * 1024);
        string big = "{\"preferences\":[{\"category\":\"Documents\",\"inApp\":false,\"email\":false}],\"padding\":\"" + padding + "\"}";
        using HttpResponseMessage tooLarge = await admin.PutAsync("/api/v1/notifications/preferences", new StringContent(big, Encoding.UTF8, "application/json"));
        Assert.True(tooLarge.StatusCode is HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.BadRequest, $"Oversized body returned {(int)tooLarge.StatusCode}");
        Assert.True((await (await admin.GetAsync("/api/v1/notifications/preferences")).ReadAsync<NotificationPreferencesResponse>()).Preferences
            .Single(p => p.Category == "Documents").InApp); // the oversized request changed nothing
        string small = "{\"preferences\":[{\"category\":\"Documents\",\"inApp\":true,\"email\":false}],\"padding\":\"" + padding[..(512 * 1024)] + "\"}";
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsync("/api/v1/notifications/preferences", new StringContent(small, Encoding.UTF8, "application/json"))).StatusCode);

        Guid category = await CategoryAsync(admin);
        DocumentDetailsResponse upload = await UploadAsync(admin, category, SampleFiles.Pdf("Large fictional", padTo: 2 * 1024 * 1024), "large.pdf", Pdf);
        Assert.True(upload.CurrentVersion!.FileSizeBytes > 1024 * 1024);
        Assert.Equal(SecurityPolicy.Domain.Documents.MalwareScanStatus.NotScanned, await Factory.WithDbAsync(db => db.DocumentVersions
            .Where(v => v.Id == upload.CurrentVersion.Id).Select(v => v.MalwareScanStatus).SingleAsync()));
    }

    [DockerFact]
    public async Task PermanentDeletionRemovesBookmarksAndNotificationsOfTheDocument()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        DocumentDetailsResponse document = await IndexedPolicyAsync(admin, category, "Fictional Retired Policy", "Internal", "Old fictional rule.");
        Assert.Equal(HttpStatusCode.NoContent, (await employee.PutAsync($"/api/v1/documents/{document.Id}/bookmark", null)).StatusCode);
        await UploadVersionAsync(admin, document.Id, Policy("Fictional Retired Policy", "Newer fictional rule."), "retired-v2.docx", Docx);
        await WaitForIndexedAsync((await (await admin.GetAsync($"/api/v1/documents/{document.Id}")).ReadAsync<DocumentDetailsResponse>()).CurrentVersion!.Id);
        Assert.True(await Factory.WithDbAsync(db => db.Notifications.AnyAsync(n => n.DocumentId == document.Id)));

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/v1/documents/{document.Id}/archive", null)).StatusCode);
        using HttpResponseMessage deleted = await admin.PostAsJsonAsync($"/api/v1/documents/{document.Id}/delete", new DeleteDocumentRequest("Fictional Retired Policy"));
        Assert.True(deleted.IsSuccessStatusCode, $"Deletion returned {(int)deleted.StatusCode}");
        Assert.False(await Factory.WithDbAsync(db => db.DocumentBookmarks.AnyAsync(b => b.DocumentId == document.Id)));
        Assert.False(await Factory.WithDbAsync(db => db.Notifications.AnyAsync(n => n.DocumentId == document.Id)));
        Assert.Empty((await (await employee.GetAsync("/api/v1/bookmarks")).ReadAsync<PagedResponse<BookmarkResponse>>()).Items);
    }
}
