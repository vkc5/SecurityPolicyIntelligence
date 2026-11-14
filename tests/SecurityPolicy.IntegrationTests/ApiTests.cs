using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;

namespace SecurityPolicy.IntegrationTests;

public sealed class ApiTests
{
    [Theory]
    [InlineData(true, HttpStatusCode.OK, "healthy")]
    [InlineData(false, HttpStatusCode.ServiceUnavailable, "unhealthy")]
    public async Task ReadinessReflectsDependencyWithoutLeakingConfiguration(bool ready, HttpStatusCode status, string health)
    {
        await using var factory = new ApiFactory(ready);
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var response = await client.GetAsync("/health/ready");
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("{\"status\":\"" + health + "\"}", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task LivenessRemainsHealthyWhenDatabaseUnavailable()
    {
        await using var factory = new ApiFactory(false);
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var response = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.Contains("X-Trace-Id"));
    }

    [Fact]
    public async Task UnhandledExceptionsReturnSafeProblemDetails()
    {
        await using var factory = new ApiFactory(environment: "Production");
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var response = await client.GetAsync("/api/v1/test/failure");
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        string body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("PRIVATE_SENTINEL", body);
        using var problem = JsonDocument.Parse(body);
        Assert.True(problem.RootElement.TryGetProperty("traceId", out _));
    }

    [Fact]
    public async Task InvalidControllerRequestReturnsValidationProblem()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var response = await client.PostAsJsonAsync("/api/v1/test/validation", new { Name = "" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("Development", HttpStatusCode.OK)]
    [InlineData("Production", HttpStatusCode.NotFound)]
    public async Task OpenApiIsDevelopmentOnly(string environment, HttpStatusCode expected)
    {
        await using var factory = new ApiFactory(environment: environment);
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        Assert.Equal(expected, (await client.GetAsync("/openapi/v1.json")).StatusCode);
    }
}

// These routes exist only in the test assembly, never in the deployed API.
[ApiController]
[Route("api/v1/test")]
public sealed class TestFailureController : ControllerBase
{
    [HttpGet("failure")]
    public IActionResult Fail() => throw new InvalidOperationException("PRIVATE_SENTINEL");

    [HttpPost("validation")]
    public IActionResult ValidateRequest(ValidationProbe request) => Ok();
}

public sealed record ValidationProbe([Required] string Name);
