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
            .UseNpgsql(postgres.ConnectionString, npgsql => npgsql.UseVector()).Options;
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
            .UseNpgsql(postgres.ConnectionString, npgsql => npgsql.UseVector()).Options;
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

/// <summary>
/// Unavailable Docker is an explicit skip, never a passing database test. Set SPI_REQUIRE_DOCKER=true
/// (CI, acceptance runs) to turn an unavailable Docker engine into a test failure instead of a skip.
/// </summary>
public sealed class DockerFactAttribute : FactAttribute
{
    public DockerFactAttribute()
    {
        if (!DisposablePostgres.IsDockerAvailable(out string reason) && !DisposablePostgres.DockerRequired)
        {
            Skip = $"Docker unavailable ({reason}). Isolated PostgreSQL integration tests require Docker Desktop. " +
                "Set SPI_REQUIRE_DOCKER=true to fail instead of skip.";
        }
    }
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class DockerTheoryAttribute : TheoryAttribute
{
    public DockerTheoryAttribute()
    {
        if (!DisposablePostgres.IsDockerAvailable(out string reason) && !DisposablePostgres.DockerRequired)
        {
            Skip = $"Docker unavailable ({reason}). Set SPI_REQUIRE_DOCKER=true to fail instead of skip.";
        }
    }
}

internal sealed class DisposablePostgres : IAsyncDisposable
{
    /// <summary>PostgreSQL 17 with pgvector (Phase 4): same server build as the application container.</summary>
    public const string PostgresImage = "pgvector/pgvector:pg17-trixie";

    private readonly string containerName = "securitypolicy-test-" + Guid.NewGuid().ToString("N");
    private bool ownsContainer;
    public string ConnectionString { get; private set; } = string.Empty;

    private static readonly Lazy<(bool Available, string Reason)> Availability = new(Probe);

    public static bool DockerRequired =>
        string.Equals(Environment.GetEnvironmentVariable("SPI_REQUIRE_DOCKER"), "true", StringComparison.OrdinalIgnoreCase);

    public static bool IsDockerAvailable() => Availability.Value.Available;

    public static bool IsDockerAvailable(out string reason)
    {
        reason = Availability.Value.Reason;
        return Availability.Value.Available;
    }

    private static (bool, string) Probe()
    {
        if (DockerExecutable is null)
        {
            return (false, "docker CLI not found on PATH or in the Docker Desktop install folders");
        }

        try
        {
            // Docker Desktop can take a while to answer right after it starts.
            RunDocker(["info", "--format", "{{.ServerVersion}}"], timeoutSeconds: 30);
            return (true, "available");
        }
        catch (Exception exception)
        {
            return (false, exception is TimeoutException ? "docker info timed out" : "Docker engine not running or not reachable");
        }
    }

    /// <summary>
    /// Docker Desktop installs per user (LocalAppData) and adds itself to the *user* PATH only. Test hosts started
    /// before the install, or with a machine-only PATH (some IDE/sandbox shells), cannot find it — the cause of the
    /// earlier skipped run. Resolve the CLI from PATH first, then from the standard install locations.
    /// </summary>
    internal static readonly string? DockerExecutable = ResolveDocker();

    private static string? ResolveDocker()
    {
        string name = OperatingSystem.IsWindows() ? "docker.exe" : "docker";
        IEnumerable<string> pathDirectories = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var candidates = new List<string>(pathDirectories.Select(directory => Path.Combine(directory.Trim('"'), name)));
        if (OperatingSystem.IsWindows())
        {
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "DockerDesktop", "resources", "bin", name));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Docker", "Docker", "resources", "bin", name));
        }
        else
        {
            candidates.AddRange(["/usr/local/bin/docker", "/usr/bin/docker", "/opt/homebrew/bin/docker"]);
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>Creates an additional empty database inside this disposable server.</summary>
    public async Task<string> CreateDatabaseAsync(string name)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-z][a-z0-9_]{1,62}$"))
        {
            throw new ArgumentException("Invalid test database name.", nameof(name));
        }

        await using (var connection = new NpgsqlConnection(ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", connection);
            await command.ExecuteNonQueryAsync();
        }

        return new NpgsqlConnectionStringBuilder(ConnectionString) { Database = name }.ConnectionString;
    }

    public static async Task<DisposablePostgres> StartAsync()
    {
        var instance = new DisposablePostgres();
        string password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        try
        {
            RunDocker(["run", "--rm", "-d", "--name", instance.containerName,
                "-e", "POSTGRES_PASSWORD", "-e", "POSTGRES_DB=isolated_test",
                "-p", "127.0.0.1::5432", PostgresImage], password, timeoutSeconds: 180);
            instance.ownsContainer = true;
            string mapping = RunDocker(["port", instance.containerName, "5432/tcp"]).Trim();
            int port = int.Parse(mapping.Split(':')[^1], System.Globalization.CultureInfo.InvariantCulture);
            instance.ConnectionString = new NpgsqlConnectionStringBuilder
            {
                Host = "127.0.0.1",
                Port = port,
                Database = "isolated_test",
                Username = "postgres",
                Password = password,
                Timeout = 2,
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
            RunDocker(["rm", "-f", "-v", containerName], timeoutSeconds: 30);
            ownsContainer = false;
        }

        return ValueTask.CompletedTask;
    }

    private static string RunDocker(string[] arguments, string? password = null, int timeoutSeconds = 30)
    {
        var start = new ProcessStartInfo(DockerExecutable ?? "docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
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
