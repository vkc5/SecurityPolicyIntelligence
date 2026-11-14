using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SecurityPolicy.Application.Abstractions;

namespace SecurityPolicy.IntegrationTests;

internal sealed class ApiFactory(bool ready = true, string environment = "Development")
    : WebApplicationFactory<SecurityPolicy.Api.Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);
        // Synthetic test-only credentials; this connection is replaced with a readiness stub.
        builder.UseSetting("ConnectionStrings:Database",
            "Host=127.0.0.1;Port=1;Database=isolated_test;Username=test_only;Password=test_only;Timeout=1");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDatabaseReadiness>();
            services.AddScoped<IDatabaseReadiness>(_ => new ReadinessStub(ready));
            services.AddControllers().AddApplicationPart(typeof(TestFailureController).Assembly);
        });
    }

    private sealed class ReadinessStub(bool ready) : IDatabaseReadiness
    {
        public Task<bool> CanConnectAsync(CancellationToken cancellationToken) => Task.FromResult(ready);
    }
}
