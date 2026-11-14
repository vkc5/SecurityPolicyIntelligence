using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SecurityPolicy.Domain.Entities;
using SecurityPolicy.Infrastructure.Persistence;

namespace SecurityPolicy.IntegrationTests;

public sealed class DatabaseTests
{
    [DockerFact]
    [Trait("Category", "Database")]
    public async Task MigrationsPersistenceAndApiReadinessUseIsolatedPostgres()
    {
        await using var postgres = await DisposablePostgres.StartAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(postgres.ConnectionString).Options;
        await using (var context = new ApplicationDbContext(options))
        {
            Assert.False(context.Database.HasPendingModelChanges());
            await context.Database.MigrateAsync();
            Assert.Contains("20261114000100_InitialCreate", await context.Database.GetAppliedMigrationsAsync());
            context.SystemRecords.Add(new SystemRecord("Fictional foundation verification"));
            await context.SaveChangesAsync();
        }

        await postgres.RestartAsync();
        options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(postgres.ConnectionString).Options;
        await using (var context = new ApplicationDbContext(options))
        {
            Assert.True(await context.Database.CanConnectAsync());
            SystemRecord record = await context.SystemRecords.SingleAsync();
            Assert.Equal("Fictional foundation verification", record.Name);
            Assert.Equal(TimeSpan.Zero, record.CreatedAtUtc.Offset);
        }

        await using var api = new WebApplicationFactory<SecurityPolicy.Api.Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("ConnectionStrings:Database", postgres.ConnectionString);
            });
        using var client = api.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
    }
}

/// <summary>Unavailable Docker is an explicit skip, never a passing database test.</summary>
public sealed class DockerFactAttribute : FactAttribute
{
    public DockerFactAttribute()
    {
        if (!DisposablePostgres.IsDockerAvailable())
        {
            Skip = "Docker CLI/engine unavailable. Isolated PostgreSQL integration test requires Docker Desktop.";
        }
    }
}

internal sealed class DisposablePostgres : IAsyncDisposable
{
    private readonly string containerName = "securitypolicy-test-" + Guid.NewGuid().ToString("N");
    private bool ownsContainer;
    public string ConnectionString { get; private set; } = string.Empty;

    public static bool IsDockerAvailable()
    {
        try
        {
            RunDocker(["info", "--format", "{{.ServerVersion}}"], timeoutSeconds: 10);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static async Task<DisposablePostgres> StartAsync()
    {
        var instance = new DisposablePostgres();
        string password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        try
        {
            RunDocker(["run", "--rm", "-d", "--name", instance.containerName,
                "-e", "POSTGRES_PASSWORD", "-e", "POSTGRES_DB=isolated_test",
                "-p", "127.0.0.1::5432", "postgres:17"], password, timeoutSeconds: 180);
            instance.ownsContainer = true;
            string mapping = RunDocker(["port", instance.containerName, "5432/tcp"]).Trim();
            int port = int.Parse(mapping.Split(':')[^1], System.Globalization.CultureInfo.InvariantCulture);
            instance.ConnectionString = new NpgsqlConnectionStringBuilder
            {
                Host = "127.0.0.1", Port = port, Database = "isolated_test",
                Username = "postgres", Password = password, Timeout = 2,
                IncludeErrorDetail = false
            }.ConnectionString;
            await instance.WaitForDatabaseAsync();
            return instance;
        }
        catch
        {
            await instance.DisposeAsync();
            throw;
        }
    }

    public async Task RestartAsync()
    {
        RunDocker(["restart", containerName], timeoutSeconds: 45);
        // Restart invalidates pooled sockets; probe readiness with fresh connections.
        NpgsqlConnection.ClearAllPools();
        // Docker can assign a new ephemeral host port after a container restart.
        string mapping = RunDocker(["port", containerName, "5432/tcp"]).Trim();
        var connection = new NpgsqlConnectionStringBuilder(ConnectionString)
        {
            Port = int.Parse(mapping.Split(':')[^1], System.Globalization.CultureInfo.InvariantCulture)
        };
        ConnectionString = connection.ConnectionString;
        await WaitForDatabaseAsync();
    }

    private async Task WaitForDatabaseAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (!timeout.IsCancellationRequested)
        {
            try
            {
                await using var connection = new NpgsqlConnection(ConnectionString);
                await connection.OpenAsync(timeout.Token);
                return;
            }
            catch (NpgsqlException) when (!timeout.IsCancellationRequested)
            {
                await Task.Delay(500, timeout.Token);
            }
        }

        throw new TimeoutException("Isolated PostgreSQL did not become ready.");
    }

    public ValueTask DisposeAsync()
    {
        if (ownsContainer)
        {
            // Only the random container created by this instance may be removed.
            RunDocker(["rm", "-f", containerName], timeoutSeconds: 30);
            ownsContainer = false;
        }

        return ValueTask.CompletedTask;
    }

    private static string RunDocker(string[] arguments, string? password = null, int timeoutSeconds = 30)
    {
        var start = new ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        };
        foreach (string argument in arguments) { start.ArgumentList.Add(argument); }
        if (password is not null) { start.Environment["POSTGRES_PASSWORD"] = password; }
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Docker could not start.");
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeoutSeconds * 1000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("Docker command timed out.");
        }
        Task.WaitAll(output, error);
        if (process.ExitCode != 0)
        {
            // Do not include Docker's raw error text or environment in test reports.
            throw new InvalidOperationException("Docker command failed. Check Docker Desktop and image availability.");
        }
        return output.Result;
    }
}
