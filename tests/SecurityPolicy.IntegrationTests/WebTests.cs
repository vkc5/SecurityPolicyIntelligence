using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using SecurityPolicy.Web.ApiClients;

namespace SecurityPolicy.IntegrationTests;

public sealed class WebTests
{
    [Theory]
    [InlineData(true, "Ready")]
    [InlineData(false, "Not ready")]
    public async Task HomepageCommunicatesWithRealApiPipeline(bool ready, string expected)
    {
        await using var api = new ApiFactory(ready);
        // Start the API TestServer before passing its HTTP handler to MVC.
        using var apiClient = api.CreateClient();
        await using var web = new WebApplicationFactory<SecurityPolicy.Web.Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Api:BaseUrl", "https://localhost:7002");
                builder.ConfigureTestServices(services =>
                    services.AddHttpClient<FoundationApiClient>()
                        .ConfigurePrimaryHttpMessageHandler(() => api.Server.CreateHandler()));
            });
        using var client = web.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var response = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Connected", body);
        Assert.Contains(expected, body);
        Assert.True(response.Headers.Contains("Content-Security-Policy"));
    }

    [Fact]
    public async Task HomepageSurvivesUnavailableApi()
    {
        await using var web = new WebApplicationFactory<SecurityPolicy.Web.Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Api:BaseUrl", "https://localhost:7002");
                builder.ConfigureTestServices(services =>
                    services.AddHttpClient<FoundationApiClient>()
                        .ConfigurePrimaryHttpMessageHandler(() => new OfflineHandler()));
            });
        using var client = web.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        string body = await client.GetStringAsync("/");
        Assert.Contains("Unavailable", body);
        Assert.Contains("Not checked", body);
        Assert.DoesNotContain("PRIVATE_SENTINEL", body);
    }

    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("PRIVATE_SENTINEL");
    }
}
