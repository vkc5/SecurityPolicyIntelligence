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
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "spi-tests", Guid.NewGuid().ToString("N"));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);
        // Synthetic test-only credentials; this connection is replaced with a readiness stub.
        builder.UseSetting("ConnectionStrings:Database",
            "Host=127.0.0.1;Port=1;Database=isolated_test;Username=test_only;Password=test_only;Timeout=1");
        // Required since Phase 2 (email link origin); isolated key and document folders keep tests off developer data.
        builder.UseSetting("App:PublicBaseUrl", "https://localhost:7001");
        builder.UseSetting("DataProtection:KeysPath", Path.Combine(scratch, "keys"));
        builder.UseSetting("DocumentStorage:RootPath", Path.Combine(scratch, "documents"));
        // Phase 3: no background processing against the unreachable stub database.
        builder.UseSetting("DocumentProcessing:Enabled", "false");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDatabaseReadiness>();
            services.AddScoped<IDatabaseReadiness>(_ => new ReadinessStub(ready));
            services.AddControllers().AddApplicationPart(typeof(TestFailureController).Assembly);
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        TestFolders.TryDelete(scratch);
    }

    private sealed class ReadinessStub(bool ready) : IDatabaseReadiness
    {
        public Task<bool> CanConnectAsync(CancellationToken cancellationToken) => Task.FromResult(ready);
    }
}

internal static class TestFolders
{
    public static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort: temporary test folders under %TEMP% only.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
