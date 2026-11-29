using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Web.ApiClients;

namespace SecurityPolicy.IntegrationTests.Phase2;

/// <summary>Browser-style flows through MVC → API → PostgreSQL using the real hosts in memory.</summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class WebFlowTests(PostgresServerFixture postgres) : Phase2Test(postgres)
{
    private const string Admin = "admin@example.test";
    private WebApplicationFactory<SecurityPolicy.Web.Program>? web;

    private WebApplicationFactory<SecurityPolicy.Web.Program> Web => web ??= CreateWeb();

    [DockerFact]
    public async Task LoginCreatesServerSideSessionWithoutExposingTheApiToken()
    {
        await Factory.BootstrapAsync(Admin, Api.Password);
        using HttpClient browser = Browser();
        using HttpResponseMessage login = await LoginAsync(browser, Admin, Api.Password);
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.Equal("/Dashboard", login.Headers.Location?.OriginalString);

        string cookie = login.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("__Host-spi.session=", StringComparison.Ordinal));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);

        // The cookie only references a server-side ticket: no claims, no API token inside it.
        string value = cookie.Split(';')[0]["__Host-spi.session=".Length..];
        var options = Web.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(CookieAuthenticationDefaults.AuthenticationScheme);
        var ticket = options.TicketDataFormat.Unprotect(Uri.UnescapeDataString(value));
        Assert.NotNull(ticket);
        Assert.Null(ticket!.Properties.GetTokenValue(SessionTokens.ApiSession));
        Assert.All(ticket.Principal.Claims, c => Assert.EndsWith("SessionId", c.Type, StringComparison.Ordinal));

        string dashboard = await browser.GetStringAsync("/Dashboard");
        Assert.Contains("Administrator", dashboard, StringComparison.Ordinal);
        Assert.Contains("Pending invitations", dashboard, StringComparison.Ordinal);
    }

    [DockerFact]
    public async Task InvalidCredentialsShowGenericErrorAndPostsRequireAntiforgery()
    {
        await Factory.BootstrapAsync(Admin, Api.Password);
        using HttpClient browser = Browser();
        using HttpResponseMessage failed = await LoginAsync(browser, Admin, "Wrong-Password-1!");
        Assert.Equal(HttpStatusCode.OK, failed.StatusCode);
        string html = await failed.Content.ReadAsStringAsync();
        Assert.Contains("email address or password is incorrect", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Wrong-Password-1!", html, StringComparison.Ordinal);

        using var noToken = new FormUrlEncodedContent(new Dictionary<string, string> { ["Email"] = Admin, ["Password"] = Api.Password });
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsync("/Account/Login", noToken)).StatusCode);
    }

    [DockerTheory]
    [InlineData("https://evil.example/phish")]
    [InlineData("//evil.example/phish")]
    [InlineData("/\\evil.example")]
    public async Task ExternalReturnUrlsAreIgnored(string returnUrl)
    {
        await Factory.BootstrapAsync(Admin, Api.Password);
        using HttpClient browser = Browser();
        using HttpResponseMessage login = await LoginAsync(browser, Admin, Api.Password, returnUrl);
        Assert.Equal("/Dashboard", login.Headers.Location?.OriginalString);
    }

    [DockerFact]
    public async Task LocalReturnUrlIsHonoured()
    {
        await Factory.BootstrapAsync(Admin, Api.Password);
        using HttpClient browser = Browser();
        using HttpResponseMessage login = await LoginAsync(browser, Admin, Api.Password, "/Documents?search=policy");
        Assert.Equal("/Documents?search=policy", login.Headers.Location?.OriginalString);
    }

    [DockerFact]
    public async Task AnonymousUsersAreSentToLoginAndEmployeesCannotOpenAdministration()
    {
        using HttpClient anonymous = Browser();
        using HttpResponseMessage protectedPage = await anonymous.GetAsync("/Dashboard");
        Assert.Equal(HttpStatusCode.Redirect, protectedPage.StatusCode);
        Assert.StartsWith("https://localhost/Account/Login", protectedPage.Headers.Location?.ToString(), StringComparison.Ordinal);

        using HttpClient admin = await Factory.AdminAsync();
        await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        using HttpClient browser = Browser();
        await LoginAsync(browser, "employee@example.test", Api.Password);
        using HttpResponseMessage denied = await browser.GetAsync("/Admin/Users");
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        Assert.Contains("/Account/AccessDenied", denied.Headers.Location?.ToString(), StringComparison.Ordinal);
        string dashboard = await browser.GetStringAsync("/Dashboard");
        Assert.Contains("Employee workspace", dashboard, StringComparison.Ordinal);
        Assert.DoesNotContain("/Admin/Users", dashboard, StringComparison.Ordinal);
    }

    [DockerFact]
    public async Task LogoutEndsTheBrowserSessionAndRevokesTheApiSession()
    {
        await Factory.BootstrapAsync(Admin, Api.Password);
        using HttpClient browser = Browser();
        await LoginAsync(browser, Admin, Api.Password);
        string dashboard = await browser.GetStringAsync("/Dashboard");

        using HttpResponseMessage logout = await browser.PostAsync("/Account/Logout",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = Token(dashboard) }));
        Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/Dashboard")).StatusCode);
        Assert.Equal(0, await Factory.WithDbAsync(db => db.UserSessions.CountAsync(s => s.RevokedAtUtc == null)));
    }

    [DockerFact]
    public async Task RevokedApiSessionSignsTheBrowserOut()
    {
        await Factory.BootstrapAsync(Admin, Api.Password);
        using HttpClient browser = Browser();
        await LoginAsync(browser, Admin, Api.Password);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/Documents")).StatusCode);

        await Factory.WithDbAsync(db => db.Database.ExecuteSqlRawAsync("UPDATE \"UserSessions\" SET \"RevokedAtUtc\" = now()"));
        using HttpResponseMessage after = await browser.GetAsync("/Documents");
        Assert.Equal(HttpStatusCode.Redirect, after.StatusCode);
        Assert.Contains("/Account/Login", after.Headers.Location?.ToString(), StringComparison.Ordinal);
    }

    [DockerFact]
    public async Task DocumentsAreDownloadedThroughMvcWithTheirOriginalBytes()
    {
        using HttpClient admin = await Factory.AdminAsync(Admin);
        Guid category = (await (await admin.PostAsJsonAsync("/api/v1/categories", new CategoryRequest("Web", null))).ReadAsync<CategoryResponse>()).Id;
        byte[] pdf = SampleFiles.Pdf("download through MVC");
        DocumentDetailsResponse doc = await (await admin.PostAsync("/api/v1/documents", SampleFiles.Upload(pdf, "web.pdf", "application/pdf",
            ("Title", "Web download"), ("CategoryId", category.ToString()), ("Classification", "Internal")))).ReadAsync<DocumentDetailsResponse>();

        using HttpClient browser = Browser();
        await LoginAsync(browser, Admin, Api.Password);
        string library = await browser.GetStringAsync("/Documents");
        Assert.Contains("Web download", library, StringComparison.Ordinal);
        using HttpResponseMessage download = await browser.GetAsync($"/Documents/Download/{doc.Id}");
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("application/pdf", download.Content.Headers.ContentType?.MediaType);
        Assert.Equal(pdf, await download.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"/Documents/Details/{Guid.NewGuid()}")).StatusCode);
    }

    [DockerFact]
    public async Task PasswordResetLinkFromEmailWorksInTheBrowser()
    {
        await Factory.BootstrapAsync(Admin, Api.Password);
        using HttpResponseMessage forgot = await Factory.Client().PostAsJsonAsync("/api/v1/auth/forgot-password", new { email = Admin });
        Assert.True(forgot.IsSuccessStatusCode);
        string link = EmailLink(await Factory.Email.WaitForAsync(Admin, "password-reset"));

        using HttpClient browser = Browser();
        string form = await FollowEmailLinkAsync(browser, link, "/Account/ResetPassword");
        Assert.DoesNotContain("invalid or incomplete", form, StringComparison.Ordinal);

        using HttpResponseMessage reset = await browser.PostAsync("/Account/ResetPassword", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["UserId"] = Hidden(form, "UserId"),
            ["Token"] = Hidden(form, "Token"),
            ["NewPassword"] = Api.OtherPassword,
            ["ConfirmPassword"] = Api.OtherPassword,
            ["__RequestVerificationToken"] = Token(form)
        }));
        Assert.Equal(HttpStatusCode.Redirect, reset.StatusCode);
        Assert.Equal("/Account/Login", reset.Headers.Location?.OriginalString);

        using HttpResponseMessage login = await LoginAsync(Browser(), Admin, Api.OtherPassword);
        Assert.Equal("/Dashboard", login.Headers.Location?.OriginalString);
    }

    [DockerFact]
    public async Task EmailVerificationLinkFromEmailWorksInTheBrowser()
    {
        using HttpClient admin = await Factory.AdminAsync(Admin);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync("/api/v1/profile/email-verification", null)).StatusCode);
        string link = EmailLink(await Factory.Email.WaitForAsync(Admin, "email-verification"));

        using HttpClient browser = Browser();
        string form = await FollowEmailLinkAsync(browser, link, "/Account/ConfirmEmail");
        Assert.DoesNotContain("invalid or incomplete", form, StringComparison.Ordinal);

        using HttpResponseMessage confirm = await browser.PostAsync("/Account/ConfirmEmail", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["UserId"] = Hidden(form, "UserId"),
            ["Token"] = Hidden(form, "Token"),
            ["__RequestVerificationToken"] = Token(form)
        }));
        Assert.Contains("Your email address is verified.", await confirm.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    private static string EmailLink(SecurityPolicy.Application.Abstractions.EmailMessage message)
    {
        Match match = Regex.Match(message.TextBody, @"https://localhost:7001(?<path>/Account/\w+\?\S+)");
        Assert.True(match.Success, "The email did not contain an action link.");
        return match.Groups["path"].Value;
    }

    /// <summary>Opens an emailed link like a browser: the token is moved out of the URL, then the clean page renders.</summary>
    private static async Task<string> FollowEmailLinkAsync(HttpClient browser, string link, string cleanPath)
    {
        using HttpResponseMessage first = await browser.GetAsync(link);
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        Assert.Equal(cleanPath, first.Headers.Location?.OriginalString);
        return await browser.GetStringAsync(cleanPath);
    }

    private static string Hidden(string html, string name)
    {
        Match match = Regex.Match(html, $"type=\"hidden\"[^>]*name=\"{name}\"[^>]*value=\"(?<v>[^\"]*)\"|name=\"{name}\"[^>]*value=\"(?<v>[^\"]*)\"");
        Assert.True(match.Success && match.Groups["v"].Value.Length > 0, $"The page did not carry the {name} field.");
        return System.Net.WebUtility.HtmlDecode(match.Groups["v"].Value);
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

    private static async Task<HttpResponseMessage> LoginAsync(HttpClient browser, string email, string password, string? returnUrl = null)
    {
        string page = await browser.GetStringAsync("/Account/Login");
        var fields = new Dictionary<string, string>
        {
            ["Email"] = email,
            ["Password"] = password,
            ["__RequestVerificationToken"] = Token(page)
        };
        if (returnUrl is not null)
        {
            fields["ReturnUrl"] = returnUrl;
        }

        return await browser.PostAsync("/Account/Login", new FormUrlEncodedContent(fields));
    }

    private static string Token(string html)
    {
        Match match = Regex.Match(html, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"(?<v>[^\"]+)\"");
        Assert.True(match.Success, "No antiforgery token was rendered.");
        return match.Groups["v"].Value;
    }
}
