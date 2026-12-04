using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using SecurityPolicy.IntegrationTests.Phase2;
using SecurityPolicy.Web.ApiClients;

namespace SecurityPolicy.IntegrationTests.Phase4;

/// <summary>Browser-style flows through MVC → API for the assistant and the AI administration pages.</summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed partial class AssistantWebTests(PostgresServerFixture postgres) : Phase4TestBase(postgres)
{
    private WebApplicationFactory<SecurityPolicy.Web.Program>? web;

    public override async Task DisposeAsync()
    {
        if (web is not null)
        {
            await web.DisposeAsync();
        }

        await base.DisposeAsync();
    }

    [DockerFact]
    public async Task EmployeeAsksThroughTheWebAndSeesAnEncodedAnswerWithVerifiedSources()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        await IndexedPolicyAsync(admin, category, "Fictional Remote Work Policy", "Internal", "Remote employees must connect through the corporate VPN.");
        await Factory.CreateActiveUserAsync(admin, "employee@example.test");

        using HttpClient browser = Browser();
        await LoginAsync(browser, "employee@example.test");
        string page = await browser.GetStringAsync("/Assistant");
        Assert.Contains("AI Assistant", page, StringComparison.Ordinal);
        Assert.Contains("Test mode", page, StringComparison.Ordinal); // test providers are labelled, never presented as real AI
        Assert.DoesNotContain("<script>", Regex.Replace(page, "<script src=[^>]+></script>", string.Empty), StringComparison.Ordinal);

        using HttpResponseMessage asked = await browser.PostAsync("/Assistant/Ask", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Form.Question"] = "Must remote employees connect through the corporate VPN?",
            ["__RequestVerificationToken"] = Token(page)
        }));
        Assert.Equal(HttpStatusCode.Redirect, asked.StatusCode);
        string location = asked.Headers.Location!.OriginalString;
        Assert.Matches("^/Assistant/Index/[0-9a-f-]{36}#latest$", location);

        string conversation = await browser.GetStringAsync(location.Split('#')[0]);
        Assert.Contains("Remote employees must connect through the corporate VPN.", conversation, StringComparison.Ordinal);
        Match source = SourceLink().Match(conversation);
        Assert.True(source.Success);
        string evidence = await browser.GetStringAsync(WebUtility.HtmlDecode(source.Groups["href"].Value));
        Assert.Contains("Verified against the stored text", evidence, StringComparison.Ordinal);
        Assert.Contains("Fictional Remote Work Policy", evidence, StringComparison.Ordinal);
        Assert.Contains("Word documents have no fixed pages", evidence, StringComparison.Ordinal);

        // Model output is untrusted: markup is rendered as text, never as HTML.
        Chat.Override = _ => "{\"status\":\"answered\",\"parts\":[{\"text\":\"Remote employees must connect through the corporate VPN <img src=x onerror=alert(1)>.\",\"citations\":[\"S1\"]}]}";
        string again = await browser.GetStringAsync(location.Split('#')[0]);
        using HttpResponseMessage hostile = await browser.PostAsync("/Assistant/Ask", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Form.ConversationId"] = location.Split('#')[0].Split('/')[^1],
            ["Form.Question"] = "Must remote employees connect through the corporate VPN?",
            ["__RequestVerificationToken"] = Token(again)
        }));
        string rendered = await browser.GetStringAsync(hostile.Headers.Location!.OriginalString.Split('#')[0]);
        Assert.DoesNotContain("<img src=x", rendered, StringComparison.Ordinal);
        Assert.Contains("&lt;img src=x onerror=alert(1)&gt;", rendered, StringComparison.Ordinal);

        // Employees cannot open the AI administration pages.
        using HttpResponseMessage adminPage = await browser.GetAsync("/Admin/Ai");
        Assert.NotEqual(HttpStatusCode.OK, adminPage.StatusCode);
    }

    [DockerFact]
    public async Task AnswersRenderAsCompactStructuredHtmlWithInlineCitations()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        await IndexedPolicyAsync(admin, category, "Fictional Password Policy", "Internal", "Passwords must be at least 12 characters long.");
        await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        Chat.Override = _ => System.Text.Json.JsonSerializer.Serialize(new
        {
            status = "answered",
            parts = new object[]
            {
                new { type = "paragraph", text = "Passwords must be at least **12 characters** long.", citations = new[] { "S1" } },
                new { type = "bullet", text = "Passwords must be at least 12 characters long.", citations = new[] { "S1" } }
            }
        });

        using HttpClient browser = Browser();
        await LoginAsync(browser, "employee@example.test");
        string page = await browser.GetStringAsync("/Assistant");
        using HttpResponseMessage asked = await browser.PostAsync("/Assistant/Ask", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Form.Question"] = "What is the minimum password length?",
            ["__RequestVerificationToken"] = Token(page)
        }));
        string conversation = await browser.GetStringAsync(asked.Headers.Location!.OriginalString.Split('#')[0]);
        Match answer = Regex.Match(conversation, "<div class=\"answer\" id=\"answer-[0-9a-f]{32}\">(?<html>.*?)</div>", RegexOptions.Singleline);
        Assert.True(answer.Success);
        string html = answer.Groups["html"].Value;
        // The original layout bug: Razor whitespace inside a pre-wrap paragraph indented the text and pushed citations
        // onto their own lines. The answer markup now contains no whitespace between tags at all.
        Assert.StartsWith("<p dir=\"auto\">Passwords must be at least <strong>12 characters</strong> long.<span class=\"citations\" dir=\"ltr\"><a class=\"citation-chip\"",
            html, StringComparison.Ordinal);
        Assert.DoesNotMatch(">\\s+<", html);
        Assert.DoesNotContain("\n", html, StringComparison.Ordinal);
        Assert.Contains("<ul class=\"answer-list\" dir=\"auto\"><li dir=\"auto\">Passwords must be at least 12 characters long.<span class=\"citations\"", html, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(conversation, "id=\"latest\""));
    }

    [DockerFact]
    public async Task AdministratorsDeleteArchivedDocumentsThroughATypedConfirmationPage()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        var document = await IndexedPolicyAsync(admin, category, "Fictional Parking Policy", "Internal", "Visitors park in zone B.");
        using HttpClient browser = Browser();
        await LoginAsync(browser, "admin@example.test");

        string active = await browser.GetStringAsync($"/Admin/Documents/Delete/{document.Id}");
        Assert.Contains("Only archived documents can be deleted", active, StringComparison.Ordinal);
        Assert.DoesNotContain("Delete permanently</button>", active, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/v1/documents/{document.Id}/archive", null)).StatusCode);
        Assert.Contains($"/Admin/Documents/Delete/{document.Id}", await browser.GetStringAsync($"/Admin/Documents/Details/{document.Id}"), StringComparison.Ordinal);
        string page = await browser.GetStringAsync($"/Admin/Documents/Delete/{document.Id}");
        Assert.Contains("This cannot be undone", page, StringComparison.Ordinal);

        using HttpResponseMessage wrong = await browser.PostAsync($"/Admin/Documents/Delete/{document.Id}", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Form.ConfirmTitle"] = "Parking",
            ["__RequestVerificationToken"] = Token(page)
        }));
        Assert.Equal(HttpStatusCode.OK, wrong.StatusCode); // the page is shown again with the error
        Assert.Contains("Type the document title exactly", await wrong.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using HttpResponseMessage confirmed = await browser.PostAsync($"/Admin/Documents/Delete/{document.Id}", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Form.ConfirmTitle"] = "Fictional Parking Policy",
            ["__RequestVerificationToken"] = Token(page)
        }));
        Assert.Equal(HttpStatusCode.Redirect, confirmed.StatusCode);
        Assert.Equal("/Admin/Documents", confirmed.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/v1/documents/{document.Id}")).StatusCode);
    }

    [DockerFact]
    public async Task AdministratorsSeeIndexingStatusAndRetrievalDiagnostics()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        await IndexedPolicyAsync(admin, category, "Fictional Backup Procedure", "Internal", "Daily backups are retained for 35 days.");
        using HttpClient browser = Browser();
        await LoginAsync(browser, "admin@example.test");

        string page = await browser.GetStringAsync("/Admin/Ai");
        Assert.Contains("AI and indexing", page, StringComparison.Ordinal);
        Assert.Contains(TestSpace, page, StringComparison.Ordinal);
        Assert.Contains("Fictional Backup Procedure", page, StringComparison.Ordinal);
        Assert.DoesNotContain("11434", page, StringComparison.Ordinal);

        string form = await browser.GetStringAsync("/Admin/Ai/Diagnostics");
        using HttpResponseMessage diagnosed = await browser.PostAsync("/Admin/Ai/Diagnostics", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Form.Question"] = "How long are daily backups retained?",
            ["__RequestVerificationToken"] = Token(form)
        }));
        string html = await diagnosed.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, diagnosed.StatusCode);
        Assert.Contains("Candidates", html, StringComparison.Ordinal);
        Assert.Contains("None of these numbers is a confidence percentage", html, StringComparison.Ordinal);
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

    private static string Token(string html) =>
        TokenPattern().Match(html).Groups["v"].Value;

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"(?<v>[^\"]+)\"|name=\"__RequestVerificationToken\"[^>]*value=\"(?<v>[^\"]+)\"")]
    private static partial Regex TokenPattern();

    [GeneratedRegex("href=\"(?<href>/Assistant/Source/[^\"]+)\"")]
    private static partial Regex SourceLink();
}
