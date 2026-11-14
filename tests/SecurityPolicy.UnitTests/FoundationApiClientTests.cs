using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging.Abstractions;
using SecurityPolicy.Contracts.Responses;
using SecurityPolicy.Web.ApiClients;

namespace SecurityPolicy.UnitTests;

public sealed class FoundationApiClientTests
{
    [Theory]
    [InlineData("http://localhost:7002", false)]
    [InlineData("https://localhost:7002", true)]
    [InlineData("https://user:password@localhost", false)]
    [InlineData("https://localhost/path", false)]
    [InlineData("", false)]
    public void ValidatesHttpsOrigin(string url, bool expected) =>
        Assert.Equal(expected, ApiOptions.IsValidBaseUrl(new ApiOptions { BaseUrl = url }));

    [Fact]
    public async Task SeparatesLivenessFromReadiness()
    {
        using var handler = new StubHandler(request => new HttpResponseMessage(
            request.RequestUri!.AbsolutePath.EndsWith("live", StringComparison.Ordinal)
                ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable)
        {
            Content = JsonContent.Create(new HealthResponse("healthy"))
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://localhost") };
        var client = new FoundationApiClient(http, NullLogger<FoundationApiClient>.Instance);
        FoundationStatus result = await client.GetStatusAsync(CancellationToken.None);
        Assert.True(result.ApiAvailable);
        Assert.False(result.DatabaseReady);
    }

    [Fact]
    public async Task ConnectionFailureReturnsFriendlyUnavailableStatus()
    {
        using var handler = new StubHandler(_ => throw new HttpRequestException("Private provider detail"));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://localhost") };
        var client = new FoundationApiClient(http, NullLogger<FoundationApiClient>.Instance);
        Assert.Equal(new FoundationStatus(false, false), await client.GetStatusAsync(CancellationToken.None));
    }

    [Fact]
    public async Task MalformedResponseDoesNotCrashHomepage()
    {
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("not JSON", System.Text.Encoding.UTF8, "application/json")
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://localhost") };
        var client = new FoundationApiClient(http, NullLogger<FoundationApiClient>.Instance);
        Assert.Equal(new FoundationStatus(false, false), await client.GetStatusAsync(CancellationToken.None));
    }

    [Fact]
    public async Task CallerCancellationIsPropagated()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        using var handler = new StubHandler(_ => throw new OperationCanceledException(cancellation.Token));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://localhost") };
        var client = new FoundationApiClient(http, NullLogger<FoundationApiClient>.Instance);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetStatusAsync(cancellation.Token));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
