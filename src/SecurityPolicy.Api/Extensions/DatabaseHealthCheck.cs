using Microsoft.Extensions.Diagnostics.HealthChecks;
using SecurityPolicy.Application.Abstractions;

namespace SecurityPolicy.Api.Extensions;

public sealed class DatabaseHealthCheck(IDatabaseReadiness database) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            return await database.CanConnectAsync(cancellationToken)
                ? HealthCheckResult.Healthy()
                : HealthCheckResult.Unhealthy();
        }
        catch (Exception)
        {
            // Health results never expose provider exceptions or connection configuration.
            return HealthCheckResult.Unhealthy();
        }
    }
}
