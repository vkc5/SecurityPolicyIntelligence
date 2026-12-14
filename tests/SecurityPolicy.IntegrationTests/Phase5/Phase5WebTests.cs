using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using SecurityPolicy.Application.Auth;
using SecurityPolicy.Contracts.Auth;
using SecurityPolicy.IntegrationTests.Phase2;
using TestApi = SecurityPolicy.IntegrationTests.Phase2.Api;
using SecurityPolicy.Web.ApiClients;

namespace SecurityPolicy.IntegrationTests.Phase5;

/// <summary>Phase 5 pages through the MVC host: the two-step sign-in, new pages, administrator-only pages and headers.</summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class Phase5WebTests(PostgresServerFixture postgres) : Phase2Test(postgres)
{
    private const string Admin = "admin@example.test";
    private WebApplicationFactory<SecurityPolicy.Web.Program>? web;

    private WebApplicationFactory<SecurityPolicy.Web.Program> Web => web ??= CreateWeb();

    [DockerFact]
    public async Task MfaSignInHasASecondStepAndIssuesNoSessionBeforeIt()
    {
        using HttpClient admin = await Factory.AdminAsync(Admin);
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        MfaSetupResponse setup = await (await employee.PostAsJsonAsync("/api/v1/profile/mfa/setup", new MfaSetupRequest(TestApi.Password))).ReadAsync<MfaSetupResponse>();
        byte[] key = Base32.Decode(setup.ManualEntryKey);
        long step = Totp.TimeStep(DateTimeOffset.UtcNow);
        Assert.Equal(HttpStatusCode.OK, (await employee.PostAsJsonAsync("/api/v1/profile/mfa/setup/confirm",
            new MfaConfirmRequest(Totp.Compute(key, step)))).StatusCode);

        using HttpClient browser = Browser();
        using HttpResponseMessage first = await LoginAsync(browser, "employee@example.test", TestApi.Password);
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        Assert.Equal("/Account/LoginMfa", first.Headers.Location?.OriginalString);
        Assert.DoesNotContain(first.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? cookies) ? cookies : [],
            c => c.StartsWith("__Host-spi.session=", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/Dashboard")).StatusCode); // not signed in yet

        string page = await browser.GetStringAsync("/Account/LoginMfa");
        Assert.Contains("autocomplete=\"one-time-code\"", page, StringComparison.Ordinal);
        using HttpResponseMessage wrong = await browser.PostAsync("/Account/LoginMfa", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Code"] = "000000",
            ["__RequestVerificationToken"] = Token(page)
        }));
        Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);

        string retry = await wrong.Content.ReadAsStringAsync();
        using HttpResponseMessage ok = await browser.PostAsync("/Account/LoginMfa", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Code"] = Totp.Compute(key, step + 1),
            ["__RequestVerificationToken"] = Token(retry)
        }));
        Assert.Equal(HttpStatusCode.Redirect, ok.StatusCode);
        Assert.Contains(ok.Headers.GetValues("Set-Cookie"), c => c.StartsWith("__Host-spi.session=", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/Dashboard")).StatusCode);

        // Security page: the QR code is generated locally (data: URI) and the response is not cached.
        using HttpResponseMessage security = await browser.GetAsync("/Security");
        Assert.Equal(HttpStatusCode.OK, security.StatusCode);
        Assert.DoesNotContain("chart.googleapis", await security.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [DockerFact]
    public async Task Phase5PagesRenderAndAdministratorPagesStayProtected()
    {
        using HttpClient admin = await Factory.AdminAsync(Admin);
        await Factory.CreateActiveUserAsync(admin, "employee@example.test");

        using HttpClient employee = Browser();
        await LoginAsync(employee, "employee@example.test", TestApi.Password);
        foreach (string path in new[] { "/Search", "/Search?q=password&mode=keyword", "/Notifications", "/Notifications/Preferences", "/Bookmarks", "/Security", "/Dashboard" })
        {
            using HttpResponseMessage response = await employee.GetAsync(path);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path} returned {(int)response.StatusCode}");
            Assert.Equal("same-origin", response.Headers.GetValues("Cross-Origin-Opener-Policy").Single());
            Assert.Contains("script-src", response.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        }

        string dashboard = await employee.GetStringAsync("/Dashboard");
        Assert.DoesNotContain("/Admin/Evaluation", dashboard, StringComparison.Ordinal);
        using HttpResponseMessage denied = await employee.GetAsync("/Admin/Evaluation");
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        Assert.Contains("/Account/AccessDenied", denied.Headers.Location?.ToString(), StringComparison.Ordinal);
        Assert.Contains("/Account/AccessDenied", (await employee.GetAsync("/Admin/Evaluation/Analytics")).Headers.Location?.ToString(), StringComparison.Ordinal);

        using HttpClient administrator = Browser();
        await LoginAsync(administrator, Admin, TestApi.Password);
        foreach (string path in new[] { "/Admin/Evaluation", "/Admin/Evaluation/CreateDataset", "/Admin/Evaluation/Compare", "/Admin/Evaluation/Analytics", "/Dashboard" })
        {
            using HttpResponseMessage response = await administrator.GetAsync(path);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path} returned {(int)response.StatusCode}");
            // CSP (style-src 'self') blocks inline style attributes; Phase 6 found one rendered by a validation summary (P6-D05).
            Assert.DoesNotContain(" style=\"", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        // The summary is still shown when the submission is invalid.
        string form = await administrator.GetStringAsync("/Admin/Evaluation/CreateDataset");
        using HttpResponseMessage invalid = await administrator.PostAsync("/Admin/Evaluation/CreateDataset", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = Token(form),
            ["Name"] = "Phase 6 invalid",
            ["Purpose"] = "Regression",
            ["CasesJson"] = "not json"
        }));
        string invalidHtml = await invalid.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, invalid.StatusCode);
        Assert.Contains("validation-summary-errors", invalidHtml, StringComparison.Ordinal);
        Assert.Contains("The questions must be a JSON array in the format shown below.", invalidHtml, StringComparison.Ordinal);
    }

    [DockerFact]
    public async Task EmployeePagesUseTheDesignSystemAndSettingsCanBeSaved()
    {
        using HttpClient admin = await Factory.AdminAsync(Admin);
        var (_, employeeApi) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        using HttpClient browser = Browser();
        await LoginAsync(browser, "employee@example.test", TestApi.Password);

        string dashboard = await browser.GetStringAsync("/Dashboard");
        Assert.DoesNotContain("Shortcuts", dashboard, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"cat-heading\"", dashboard, StringComparison.Ordinal);

        string profile = await browser.GetStringAsync("/Profile");
        Assert.Matches("class=\"btn btn-outline btn-sm\" href=\"/Security\"", profile);

        string page = await browser.GetStringAsync("/Notifications/Preferences");
        Assert.Contains("class=\"data-table pref-table\"", page, StringComparison.Ordinal);
        var fields = new List<KeyValuePair<string, string>> { new("__RequestVerificationToken", Token(page)) };
        foreach (Match row in Regex.Matches(page, "name=\"(?<n>preferences\\[\\d+\\]\\.Category)\" value=\"(?<v>[^\"]+)\""))
        {
            fields.Add(new(row.Groups["n"].Value, row.Groups["v"].Value));
            string prefix = row.Groups["n"].Value[..^".Category".Length];
            fields.Add(new(prefix + ".InApp", row.Groups["v"].Value == "Documents" ? "false" : "true"));
            fields.Add(new(prefix + ".Email", "false"));
        }

        using HttpResponseMessage saved = await browser.PostAsync("/Notifications/Preferences", new FormUrlEncodedContent(fields));
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        var stored = await (await employeeApi.GetAsync("/api/v1/notifications/preferences"))
            .ReadAsync<SecurityPolicy.Contracts.Notifications.NotificationPreferencesResponse>();
        Assert.False(stored.Preferences.Single(p => p.Category == "Documents").InApp);
        Assert.True(stored.Preferences.Single(p => p.Category == "Security").InApp);

        string bookmarks = await browser.GetStringAsync("/Bookmarks");
        Assert.Contains("No saved documents", bookmarks, StringComparison.Ordinal);
    }

    [DockerFact]
    public async Task SearchPageShowsOnlyReadableResultsAndEncodesTheQuery()
    {
        using HttpClient admin = await Factory.AdminAsync(Admin);
        await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        using HttpResponseMessage category = await admin.PostAsJsonAsync("/api/v1/categories", new SecurityPolicy.Contracts.Documents.CategoryRequest("Kestrel web", null));
        Guid categoryId = (await category.ReadAsync<SecurityPolicy.Contracts.Documents.CategoryResponse>()).Id;
        foreach (var (title, classification) in new[] { ("Fictional Kestrel Web Guide", "Internal"), ("Fictional Kestrel Web Secrets", "Restricted") })
        {
            using HttpResponseMessage upload = await admin.PostAsync("/api/v1/documents", SampleFiles.Upload(SampleFiles.Pdf(title), "kestrel.pdf", "application/pdf",
                ("Title", title), ("CategoryId", categoryId.ToString()), ("Classification", classification)));
            Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
        }

        using HttpClient browser = Browser();
        await LoginAsync(browser, "employee@example.test", TestApi.Password);
        string page = await browser.GetStringAsync("/Search?q=kestrel%20web&mode=keyword");
        Assert.Contains("Fictional Kestrel Web Guide", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Kestrel Web Secrets", page, StringComparison.Ordinal);

        string hostile = await browser.GetStringAsync("/Search?q=" + Uri.EscapeDataString("<script>alert(1)</script>"));
        Assert.DoesNotContain("<script>alert(1)</script>", hostile, StringComparison.Ordinal);
        using HttpResponseMessage tooLong = await browser.GetAsync("/Search?q=" + new string('k', 301));
        Assert.Equal(HttpStatusCode.OK, tooLong.StatusCode); // shown as a validation message, not an error page
        Assert.Contains("300", await tooLong.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    public override async Task DisposeAsync()
    {
        if (web is not null)
        {
            await web.DisposeAsync();
        }

        await base.DisposeAsync();
    }

    private WebApplicationFactory<SecurityPolicy.Web.Program> CreateWeb()
    {
        HttpMessageHandler Api() => Factory.Server.CreateHandler();
        _ = Factory.Server;
        return new WebApplicationFactory<SecurityPolicy.Web.Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Api:BaseUrl", "https://localhost:7002");
            builder.UseSetting("DataProtection:KeysPath", Path.Combine(Factory.Scratch, "web-keys"));
            builder.UseSetting("RateLimiting:AuthFormPermitsPerMinute", "1000");
            builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient<PortalApiClient>().ConfigurePrimaryHttpMessageHandler(Api);
                services.AddHttpClient<FoundationApiClient>().ConfigurePrimaryHttpMessageHandler(Api);
            });
        });
    }

    private HttpClient Browser() =>
        Web.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true });

    private static async Task<HttpResponseMessage> LoginAsync(HttpClient browser, string email, string password)
    {
        string page = await browser.GetStringAsync("/Account/Login");
        return await browser.PostAsync("/Account/Login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Email"] = email,
            ["Password"] = password,
            ["__RequestVerificationToken"] = Token(page)
        }));
    }

    private static string Token(string html)
    {
        Match match = Regex.Match(html, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"(?<v>[^\"]+)\"");
        Assert.True(match.Success, "No antiforgery token was rendered.");
        return match.Groups["v"].Value;
    }
}
