using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Configuration.UserSecrets;
using SecurityPolicy.Application.Users;
using SecurityPolicy.Domain.Identity;
using SecurityPolicy.Infrastructure.Persistence;

namespace SecurityPolicy.Api.Bootstrap;

/// <summary>
/// First-administrator setup. The password is read from standard input (never from command-line arguments,
/// never logged, never echoed). The command reports exactly which configuration sources were loaded so the
/// previous failure mode — User Secrets silently not loaded outside Development — is visible immediately.
///
/// Exit codes: 0 created or already present; 2 invalid arguments/input; 3 configuration or database not ready;
/// 4 rejected by bootstrap rules; 5 created but verification failed.
/// </summary>
public static class BootstrapCommand
{
    public const string Name = "bootstrap-admin";

    /// <param name="environmentName">Overrides ASPNETCORE_ENVIRONMENT/DOTNET_ENVIRONMENT (tests only).</param>
    public static async Task<int> RunAsync(string[] args, TextReader input, TextWriter output, TextWriter error,
        Action<WebApplicationBuilder>? configure = null, string? environmentName = null)
    {
        Dictionary<string, string?> options;
        try
        {
            options = Parse(args);
        }
        catch (ArgumentException exception)
        {
            await error.WriteLineAsync(exception.Message);
            await error.WriteLineAsync(Usage);
            return 2;
        }

        // Do not forward the operator's arguments into configuration.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory,
            ApplicationName = typeof(Program).Assembly.GetName().Name,
            EnvironmentName = environmentName
        });
        configure?.Invoke(builder);

        string? userSecretsId = typeof(Program).Assembly.GetCustomAttribute<UserSecretsIdAttribute>()?.UserSecretsId;
        bool secretsLoaded = IsUserSecretsSourceRegistered(builder.Configuration);
        bool secretsFileExists = userSecretsId is not null && File.Exists(PathHelper.GetSecretsPathFromSecretsId(userSecretsId));
        bool hasConnection = !string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString("Database"));

        await output.WriteLineAsync("Security Policy Intelligence — administrator bootstrap");
        await output.WriteLineAsync($"  Environment:              {builder.Environment.EnvironmentName}");
        await output.WriteLineAsync($"  Content root:             {builder.Environment.ContentRootPath}");
        await output.WriteLineAsync($"  UserSecretsId:            {userSecretsId ?? "(none)"}");
        await output.WriteLineAsync($"  User Secrets source:      {(secretsLoaded ? "registered" : "NOT registered (environment is not Development)")}");
        await output.WriteLineAsync($"  User Secrets file:        {(secretsFileExists ? "found" : "not found")}");
        await output.WriteLineAsync($"  ConnectionStrings:Database present: {(hasConnection ? "yes" : "no")}");

        if (!hasConnection)
        {
            await error.WriteLineAsync(secretsLoaded
                ? "ConnectionStrings:Database is missing. Run scripts/Initialize-Development.ps1."
                : "ConnectionStrings:Database is missing and User Secrets were not loaded. User Secrets load only when " +
                  "ASPNETCORE_ENVIRONMENT (or DOTNET_ENVIRONMENT) is 'Development'. Use scripts/Bootstrap-Administrator.ps1, " +
                  "or supply ConnectionStrings__Database as an environment variable.");
            return 3;
        }

        WebApplication app;
        try
        {
            Program.ConfigureServices(builder);
            builder.Logging.ClearProviders();
            app = builder.Build();
        }
        catch (InvalidOperationException exception)
        {
            await error.WriteLineAsync("Configuration error: " + exception.Message);
            return 3;
        }

        await using (app)
        await using (AsyncServiceScope scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            try
            {
                if (!await db.Database.CanConnectAsync())
                {
                    await error.WriteLineAsync("The database is not reachable. Start PostgreSQL (docker compose up -d --wait) and retry.");
                    return 3;
                }

                List<string> pending = [.. await db.Database.GetPendingMigrationsAsync()];
                await output.WriteLineAsync($"  Database reachable:       yes ({db.Database.GetDbConnection().Database})");
                await output.WriteLineAsync($"  Pending migrations:       {(pending.Count == 0 ? "none" : string.Join(", ", pending))}");
                if (pending.Count > 0)
                {
                    await error.WriteLineAsync("Apply migrations first: dotnet ef database update --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api");
                    return 3;
                }
            }
            catch (Exception exception) when (exception is Npgsql.NpgsqlException or InvalidOperationException or TimeoutException)
            {
                await error.WriteLineAsync($"The database check failed ({exception.GetType().Name}). Verify PostgreSQL and the connection string.");
                return 3;
            }

            if (options.ContainsKey("check-only"))
            {
                await output.WriteLineAsync("Configuration check passed. No account was created (--check-only).");
                return 0;
            }

            string? email = options.GetValueOrDefault("email") ?? builder.Configuration["Bootstrap:Email"];
            string? password = options.ContainsKey("password-stdin")
                ? (await input.ReadLineAsync())?.TrimStart('﻿')
                : builder.Configuration["Bootstrap:Password"];
            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password))
            {
                await error.WriteLineAsync("An email (--email) and a password (--password-stdin, or Bootstrap:Password) are required.");
                return 2;
            }

            await output.WriteLineAsync($"  Administrator email:      {email.Trim()}");
            BootstrapResult result = await scope.ServiceProvider.GetRequiredService<IAdministratorBootstrapper>()
                .BootstrapAsync(email, password, options.GetValueOrDefault("first-name") ?? "System",
                    options.GetValueOrDefault("last-name") ?? "Administrator", CancellationToken.None);
            password = null;

            if (result.Outcome == BootstrapOutcome.Rejected)
            {
                await error.WriteLineAsync("Bootstrap rejected: " + result.Message);
                return 4;
            }

            await output.WriteLineAsync((result.Outcome == BootstrapOutcome.Created ? "CREATED: " : "NO CHANGE: ") + result.Message);

            // Independent verification with a fresh context: the account exists, is active and is an administrator.
            await using AsyncServiceScope verifyScope = app.Services.CreateAsyncScope();
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            string normalized = email.Trim().ToUpperInvariant();
            bool verified = await (
                from user in verifyDb.Users
                join userRole in verifyDb.UserRoles on user.Id equals userRole.UserId
                join role in verifyDb.Roles on userRole.RoleId equals role.Id
                where user.NormalizedEmail == normalized && role.Name == SystemRoles.Administrator && user.Status == AccountStatus.Active
                select user.Id).AnyAsync();
            if (!verified)
            {
                await error.WriteLineAsync("VERIFICATION FAILED: no active administrator with this email was found after bootstrap.");
                return 5;
            }

            await output.WriteLineAsync("VERIFIED: an active administrator account with this email exists.");
            return 0;
        }
    }

    /// <summary>True when the host registered the User Secrets JSON provider (only in Development).</summary>
    public static bool IsUserSecretsSourceRegistered(IConfigurationBuilder configuration) =>
        configuration.Sources.OfType<JsonConfigurationSource>()
            .Any(source => string.Equals(source.Path, "secrets.json", StringComparison.OrdinalIgnoreCase));

    public const string Usage =
        "Usage: SecurityPolicy.Api bootstrap-admin --email <address> [--first-name <name>] [--last-name <name>] --password-stdin\n" +
        "       SecurityPolicy.Api bootstrap-admin --check-only";

    private static Dictionary<string, string?> Parse(string[] args)
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        string[] flags = ["password-stdin", "check-only"];
        string[] values = ["email", "first-name", "last-name"];
        for (int i = 0; i < args.Length; i++)
        {
            string key = args[i].TrimStart('-');
            if (!args[i].StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"Unexpected argument '{args[i]}'.");
            }

            if (key.Equals("password", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Passwords are never accepted as arguments. Use --password-stdin.");
            }

            if (flags.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                result[key] = "true";
            }
            else if (values.Contains(key, StringComparer.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                result[key] = args[++i];
            }
            else
            {
                throw new ArgumentException($"Unknown or incomplete option '{args[i]}'.");
            }
        }

        return result;
    }
}
