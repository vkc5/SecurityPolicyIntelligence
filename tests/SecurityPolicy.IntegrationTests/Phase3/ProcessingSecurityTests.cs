using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Contracts.Processing;
using SecurityPolicy.IntegrationTests.Phase2;
using SecurityPolicy.Tests.Shared;
using SecurityPolicy.Web.ApiClients;

namespace SecurityPolicy.IntegrationTests.Phase3;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class ProcessingSecurityTests(PostgresServerFixture postgres) : ProcessingTestBase(postgres)
{
    private WebApplicationFactory<SecurityPolicy.Web.Program>? web;

    [DockerFact]
    public async Task ProcessingEndpointsRequireAnAuthenticatedAdministrator()
    {
        using HttpClient admin = await Factory.AdminAsync();
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin), PolicyPdf(), "policy.pdf", Pdf, "Public");
        Guid versionId = document.CurrentVersion!.Id;
        await WaitForTerminalAsync(versionId);
        Guid jobId = await Factory.WithDbAsync(db => db.ProcessingJobs.Select(j => j.Id).SingleAsync());

        string[] reads =
        [
            "summary", "versions", $"versions/{versionId}", $"versions/{versionId}/history", $"documents/{document.Id}", $"jobs/{jobId}",
            "backfill", $"versions/{versionId}/preview", $"versions/{versionId}/blocks", $"versions/{versionId}/chunks"
        ];
        string[] writes = [$"versions/{versionId}/schedule", $"versions/{versionId}/retry", $"versions/{versionId}/reprocess", $"jobs/{jobId}/cancel"];
        using HttpClient anonymous = Factory.Client();
        foreach (string path in reads)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"/api/v1/processing/{path}")).StatusCode);
            // Even for a Public document, employees cannot reach extracted content or diagnostics.
            Assert.Equal(HttpStatusCode.Forbidden, (await employee.GetAsync($"/api/v1/processing/{path}")).StatusCode);
        }

        foreach (string path in writes)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync($"/api/v1/processing/{path}", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await employee.PostAsync($"/api/v1/processing/{path}", null)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await employee.PostAsJsonAsync("/api/v1/processing/backfill", new BackfillRequest(5, true))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"/api/v1/documents/{document.Id}/availability")).StatusCode);
        Assert.Equal(1, await Factory.WithDbAsync(db => db.ProcessingJobs.CountAsync())); // nothing was scheduled by the refused calls
    }

    [DockerFact]
    public async Task EmployeeAvailabilityFollowsDocumentPermissionsAndDisclosesNoDiagnostics()
    {
        using HttpClient admin = await Factory.AdminAsync();
        var (employeeId, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        Guid category = await CategoryAsync(admin);
        DocumentDetailsResponse restricted = await UploadAsync(admin, category, PolicyPdf("Restricted"), "restricted.pdf", Pdf, "Restricted");
        DocumentDetailsResponse scanned = await UploadAsync(admin, category, TestDocuments.ImageOnlyPdf(), "scan.pdf", Pdf, "Internal");
        await WaitForTerminalAsync(restricted.CurrentVersion!.Id);
        await WaitForTerminalAsync(scanned.CurrentVersion!.Id);

        using HttpResponseMessage hidden = await employee.GetAsync($"/api/v1/documents/{restricted.Id}/availability");
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        Assert.DoesNotContain("Restricted", await hidden.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/api/v1/documents/{restricted.Id}/permissions",
            new GrantPermissionRequest("User", employeeId, "View"))).StatusCode);
        string json = await (await employee.GetAsync($"/api/v1/documents/{restricted.Id}/availability")).Content.ReadAsStringAsync();
        var availability = System.Text.Json.JsonSerializer.Deserialize<DocumentAvailabilityResponse>(json, Phase2.Api.Json)!;
        Assert.Equal(("Indexed", 1), (availability.Status, availability.VersionNumber!.Value));
        Assert.DoesNotContain("chunk", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Passwords", json, StringComparison.Ordinal);

        // Failures are not explained to employees (no failure codes, no OCR diagnostics).
        string scannedJson = await (await employee.GetAsync($"/api/v1/documents/{scanned.Id}/availability")).Content.ReadAsStringAsync();
        Assert.Contains("NotIndexed", scannedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("Ocr", scannedJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(await Factory.WithDbAsync(db => db.AuditLogs.Where(a => a.Action == "document.access.denied").Select(a => a.Metadata!["operation"]).ToListAsync()),
            op => op == "availability");
    }

    [DockerFact]
    public async Task ProcessingResponsesNeverExposeStorageIdentifiersOrPaths()
    {
        using HttpClient admin = await Factory.AdminAsync();
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin), PolicyPdf(), "policy.pdf", Pdf);
        Guid versionId = document.CurrentVersion!.Id;
        await WaitForTerminalAsync(versionId);
        string identifier = await Factory.WithDbAsync(db => db.DocumentVersions.Select(v => v.StoredFileIdentifier).SingleAsync());

        foreach (string path in new[] { $"versions/{versionId}", "versions?scope=all", $"documents/{document.Id}", $"versions/{versionId}/chunks", $"versions/{versionId}/blocks" })
        {
            string body = await (await admin.GetAsync($"/api/v1/processing/{path}")).Content.ReadAsStringAsync();
            Assert.DoesNotContain(identifier, body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Factory.StorageRoot.Replace("\\", "\\\\"), body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("StoredFileIdentifier", body, StringComparison.OrdinalIgnoreCase);
        }

        using HttpResponseMessage missing = await admin.GetAsync($"/api/v1/processing/versions/{Guid.NewGuid()}/chunks");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("not_found", await missing.ProblemCodeAsync()); // ProblemDetails body with a stable code
        Assert.DoesNotContain("   at ", await missing.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [DockerFact]
    public async Task ProcessingPagesRenderExtractedTextAsEncodedPlainText()
    {
        using HttpClient admin = await Factory.AdminAsync();
        byte[] hostile = TestDocuments.Docx(
            TestDocuments.DH1("Injected <b>heading</b>"),
            TestDocuments.DP("<script>alert('spi-xss')</script> Click <a href=\"https://evil.example/\">here</a> & continue."));
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin), hostile, "hostile.docx", Docx);
        Guid versionId = document.CurrentVersion!.Id;
        await WaitForTerminalAsync(versionId);

        using HttpClient browser = Browser();
        await LoginAsync(browser, "admin@example.test");
        foreach (string page in new[] { "/Admin/Processing", $"/Admin/Processing/Details/{versionId}", $"/Admin/Processing/Content/{versionId}", $"/Admin/Processing/Chunks/{versionId}" })
        {
            using HttpResponseMessage response = await browser.GetAsync(page);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            string html = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("<script>alert", html, StringComparison.Ordinal);
            Assert.DoesNotContain("<a href=\"https://evil.example/\"", html, StringComparison.Ordinal);
            Assert.DoesNotContain(" style=\"", html, StringComparison.Ordinal); // CSP: no inline styles
            if (page.Contains("Content", StringComparison.Ordinal) || page.Contains("Chunks", StringComparison.Ordinal))
            {
                Assert.Contains("&lt;script&gt;alert(&#x27;spi-xss&#x27;)&lt;/script&gt;", html, StringComparison.Ordinal);
            }
        }

        // State-changing MVC actions require the antiforgery token.
        using var noToken = new FormUrlEncodedContent(new Dictionary<string, string>());
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsync($"/Admin/Processing/Reprocess/{versionId}", noToken)).StatusCode);
        string details = await browser.GetStringAsync($"/Admin/Processing/Details/{versionId}");
        using var withToken = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = Token(details),
            ["returnUrl"] = "https://evil.example/after"
        });
        using HttpResponseMessage reprocess = await browser.PostAsync($"/Admin/Processing/Reprocess/{versionId}", withToken);
        Assert.Equal(HttpStatusCode.Redirect, reprocess.StatusCode);
        Assert.Equal($"/Admin/Processing/Details/{versionId}", reprocess.Headers.Location?.OriginalString); // external return URL ignored
        Assert.Equal(2, await Factory.WithDbAsync(db => db.ProcessingJobs.CountAsync()));
    }

    [DockerFact]
    public async Task EmployeesCannotOpenProcessingPagesAndSeeOnlyAvailability()
    {
        using HttpClient admin = await Factory.AdminAsync();
        await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin), PolicyPdf(), "policy.pdf", Pdf, "Public");
        await WaitForTerminalAsync(document.CurrentVersion!.Id);

        using HttpClient browser = Browser();
        await LoginAsync(browser, "employee@example.test");
        using HttpResponseMessage denied = await browser.GetAsync($"/Admin/Processing/Chunks/{document.CurrentVersion.Id}");
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        Assert.Contains("/Account/AccessDenied", denied.Headers.Location?.ToString(), StringComparison.Ordinal);
        string details = await browser.GetStringAsync($"/Documents/Details/{document.Id}");
        Assert.Contains("Search readiness", details, StringComparison.Ordinal);
        Assert.Contains("Indexed", details, StringComparison.Ordinal);
        Assert.DoesNotContain("/Admin/Processing", details, StringComparison.Ordinal);
        Assert.DoesNotContain("Passwords must", details, StringComparison.Ordinal);
    }

    public override async Task DisposeAsync()
    {
        if (web is not null)
        {
            await web.DisposeAsync();
        }

        await base.DisposeAsync();
    }

    private HttpClient Browser()
    {
        web ??= CreateWeb();
        return web.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true });
    }

    private WebApplicationFactory<SecurityPolicy.Web.Program> CreateWeb()
    {
        HttpMessageHandler Handler() => Factory.Server.CreateHandler();
        _ = Factory.Server;
        return new WebApplicationFactory<SecurityPolicy.Web.Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Api:BaseUrl", "https://localhost:7002");
            builder.UseSetting("DataProtection:KeysPath", Path.Combine(Factory.Scratch, "web-keys"));
            builder.UseSetting("RateLimiting:AuthFormPermitsPerMinute", "1000");
            builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient<PortalApiClient>().ConfigurePrimaryHttpMessageHandler(Handler);
                services.AddHttpClient<FoundationApiClient>().ConfigurePrimaryHttpMessageHandler(Handler);
            });
        });
    }

    private static async Task LoginAsync(HttpClient browser, string email)
    {
        string form = await browser.GetStringAsync("/Account/Login");
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Email"] = email,
            ["Password"] = Phase2.Api.Password,
            ["__RequestVerificationToken"] = Token(form)
        });
        using HttpResponseMessage response = await browser.PostAsync("/Account/Login", content);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    private static string Token(string html)
    {
        Match match = Regex.Match(html, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"(?<v>[^\"]+)\"|name=\"__RequestVerificationToken\"[^>]*value=\"(?<v>[^\"]+)\"");
        Assert.True(match.Success, "The page did not contain an antiforgery token.");
        return WebUtility.HtmlDecode(match.Groups["v"].Value);
    }
}
