using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SecurityPolicy.Domain.Ai;
using SecurityPolicy.IntegrationTests.Phase2;
using SecurityPolicy.Web.ApiClients;
using TestApi = SecurityPolicy.IntegrationTests.Phase2.Api;

namespace SecurityPolicy.IntegrationTests.HybridAi;

/// <summary>AI provider settings and usage pages through the MVC host: administrator only, CSP-safe, the key never rendered.</summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class HybridAiWebTests(PostgresServerFixture postgres) : Phase2Test(postgres)
{
    private const string Admin = "admin@example.test";
    private const string ApiKey = "sk-web-test-not-real";
    private WebApplicationFactory<SecurityPolicy.Web.Program>? web;

    private WebApplicationFactory<SecurityPolicy.Web.Program> Web => web ??= CreateWeb();

    protected override void Configure(IWebHostBuilder builder) => builder.UseSetting("Ai:DeepSeek:ApiKey", ApiKey);

    [DockerFact]
    public async Task ProviderPagesRenderForAdministratorsOnlyAndNeverShowTheKey()
    {
        using HttpClient admin = await Factory.AdminAsync(Admin);
        await Factory.CreateActiveUserAsync(admin, "employee@example.test");

        using HttpClient employee = Browser();
        await LoginAsync(employee, "employee@example.test", TestApi.Password);
        Assert.DoesNotContain("/Admin/AiProvider", await employee.GetStringAsync("/Dashboard"), StringComparison.Ordinal);
        foreach (string path in new[] { "/Admin/AiProvider", "/Admin/AiProvider/Usage" })
        {
            using HttpResponseMessage denied = await employee.GetAsync(path);
            Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
            Assert.Contains("/Account/AccessDenied", denied.Headers.Location?.ToString(), StringComparison.Ordinal);
        }

        using HttpClient administrator = Browser();
        await LoginAsync(administrator, Admin, TestApi.Password);
        Assert.Contains("/Admin/AiProvider", await administrator.GetStringAsync("/Dashboard"), StringComparison.Ordinal);
        foreach (string path in new[] { "/Admin/AiProvider", "/Admin/AiProvider/Usage", "/Admin/AiProvider/Usage?from=2026-12-01&to=2026-12-20" })
        {
            using HttpResponseMessage response = await administrator.GetAsync(path);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path} returned {(int)response.StatusCode}");
            string html = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain(ApiKey, html, StringComparison.Ordinal);
            Assert.DoesNotContain(" style=\"", html, StringComparison.Ordinal); // CSP: no inline styles
            Assert.DoesNotContain("<script>", html, StringComparison.Ordinal);
        }

        string page = await administrator.GetStringAsync("/Admin/AiProvider");
        Assert.Contains("Configured", page, StringComparison.Ordinal);
        Assert.Contains("Local mode", page, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"Form.ApiKey\"", page, StringComparison.Ordinal); // the key is never a form field

        // Saving a non-secret change through the form keeps Local mode and is stored.
        using HttpResponseMessage saved = await administrator.PostAsync("/Admin/AiProvider", Form(page, new()
        {
            ["Form.Mode"] = "Local",
            ["Form.SpendingLimitUsd"] = "2.5"
        }));
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        AiProviderSettings stored = await Factory.WithDbAsync(db => db.AiProviderSettings.AsNoTracking().SingleAsync());
        Assert.Equal((AiOperatingMode.Local, 2.5m), (stored.Mode, stored.SpendingLimitUsd));

        // An invalid value is shown as an error and nothing changes (and the error page is still CSP-safe).
        string again = await administrator.GetStringAsync("/Admin/AiProvider");
        using HttpResponseMessage invalid = await administrator.PostAsync("/Admin/AiProvider", Form(again, new() { ["Form.TimeoutSeconds"] = "1" }));
        Assert.Equal(HttpStatusCode.OK, invalid.StatusCode);
        string errorPage = await invalid.Content.ReadAsStringAsync();
        Assert.Contains("validation-summary-errors", errorPage, StringComparison.Ordinal);
        Assert.Equal(stored.Version, await Factory.WithDbAsync(db => db.AiProviderSettings.AsNoTracking().Select(s => s.Version).SingleAsync()));
    }

    /// <summary>Posts the settings form as rendered, with the given fields overridden (the browser would send the same fields).</summary>
    private static FormUrlEncodedContent Form(string html, Dictionary<string, string> overrides)
    {
        var fields = new Dictionary<string, string> { ["__RequestVerificationToken"] = Token(html) };
        foreach (Match input in Regex.Matches(html, "<input[^>]*name=\"(?<n>Form\\.[A-Za-z]+)\"[^>]*>"))
        {
            string tag = input.Value;
            string name = input.Groups["n"].Value;
            string type = Regex.Match(tag, "type=\"(?<t>[a-z]+)\"").Groups["t"].Value;
            if (type is "checkbox" or "radio" && !tag.Contains("checked", StringComparison.Ordinal))
            {
                continue;
            }

            fields[name] = WebUtility.HtmlDecode(Regex.Match(tag, "value=\"(?<v>[^\"]*)\"").Groups["v"].Value);
        }

        foreach ((string key, string value) in overrides)
        {
            fields[key] = value;
        }

        return new FormUrlEncodedContent(fields);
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

    public override async Task DisposeAsync()
    {
        if (web is not null)
        {
            await web.DisposeAsync();
        }

        await base.DisposeAsync();
    }
}
