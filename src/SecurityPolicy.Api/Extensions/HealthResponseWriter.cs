using Microsoft.Extensions.Diagnostics.HealthChecks;
using SecurityPolicy.Contracts.Responses;

namespace SecurityPolicy.Api.Extensions;

internal static class HealthResponseWriter
{
    public static Task WriteAsync(HttpContext context, HealthReport report)
    {
        context.Response.Headers.CacheControl = "no-store";
        return context.Response.WriteAsJsonAsync(new HealthResponse(
            report.Status == HealthStatus.Healthy ? "healthy" : "unhealthy"),
            context.RequestAborted);
    }
}
