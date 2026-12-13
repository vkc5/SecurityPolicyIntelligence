using System.Diagnostics;
using System.Net;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using SecurityPolicy.Api.Bootstrap;
using SecurityPolicy.Api.Controllers;
using SecurityPolicy.Api.Extensions;
using SecurityPolicy.Api.Middleware;
using SecurityPolicy.Api.Security;
using SecurityPolicy.Application;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Domain.Identity;
using SecurityPolicy.Infrastructure;

namespace SecurityPolicy.Api;

public partial class Program
{
    public static int Main(string[] args)
    {
        // Operator command: dotnet SecurityPolicy.Api.dll bootstrap-admin --email ... --password-stdin
        if (args.Length > 0 && string.Equals(args[0], BootstrapCommand.Name, StringComparison.OrdinalIgnoreCase))
        {
            // Decode stdin as UTF-8 explicitly (and drop any BOM): the console code page would corrupt
            // non-ASCII password characters, and some PowerShell hosts prefix piped input with a BOM.
            using var stdin = new StreamReader(Console.OpenStandardInput(), new System.Text.UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
            return BootstrapCommand.RunAsync(args[1..], stdin, Console.Out, Console.Error).GetAwaiter().GetResult();
        }

        if (args.Length > 0 && string.Equals(args[0], ConfigCheckCommand.Name, StringComparison.OrdinalIgnoreCase))
        {
            return ConfigCheckCommand.Run(args[1..], Console.Out);
        }

        var builder = WebApplication.CreateBuilder(args);
        ConfigureServices(builder);
        var app = builder.Build();
        ConfigurePipeline(app);
        app.Run();
        return 0;
    }

    internal static void ConfigureServices(WebApplicationBuilder builder)
    {
        builder.Logging.ClearProviders();
        builder.Logging.AddJsonConsole(options => options.IncludeScopes = true);

        long maxUpload = builder.Configuration.GetValue<long?>($"{DocumentOptions.SectionName}:MaxUploadBytes") ?? DocumentOptions.DefaultMaxUploadBytes;
        long maxRequest = maxUpload + (1024 * 1024);
        builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = maxRequest);
        builder.Services.Configure<FormOptions>(options =>
        {
            options.MultipartBodyLengthLimit = maxRequest;
            options.ValueCountLimit = 64;
        });

        builder.Services.AddControllers(options => options.Conventions.Add(new RequireAuthenticatedSessionConvention()))
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<HttpCurrentUser>();
        builder.Services.AddScoped<ICurrentUser>(provider => provider.GetRequiredService<HttpCurrentUser>());
        builder.Services.AddScoped<IRequestContext>(provider => provider.GetRequiredService<HttpCurrentUser>());
        builder.Services.AddApplication();
        builder.Services.AddInfrastructure(builder.Configuration);
        builder.Services.AddDocumentProcessingWorker();
        builder.Services.AddAiWorkers();

        // Identity token providers (invitation, reset, verification) are data-protected: keys must survive
        // restarts or every outstanding emailed link would break.
        string keysPath = builder.Configuration["DataProtection:KeysPath"] is { Length: > 0 } configured
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SecurityPolicyIntelligence", "keys", "api");
        IDataProtectionBuilder dataProtection = builder.Services.AddDataProtection()
            .SetApplicationName("SecurityPolicyIntelligence.Api")
            .PersistKeysToFileSystem(new DirectoryInfo(keysPath));
        if (OperatingSystem.IsWindows())
        {
            dataProtection.ProtectKeysWithDpapi();
        }

        builder.Services.AddAuthentication(SessionTokenAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, SessionTokenAuthenticationHandler>(SessionTokenAuthenticationHandler.SchemeName, null);
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy(Policies.Administrator, policy => policy
                .AddAuthenticationSchemes(SessionTokenAuthenticationHandler.SchemeName)
                .RequireAuthenticatedUser()
                .RequireRole(SystemRoles.Administrator));

        // MVC (a loopback proxy in development) forwards the browser address for auditing and rate limiting.
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
            options.ForwardLimit = 1;
            options.KnownProxies.Clear();
            options.KnownNetworks.Clear();
            foreach (string proxy in builder.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? ["127.0.0.1", "::1"])
            {
                options.KnownProxies.Add(IPAddress.Parse(proxy));
            }
        });

        AddRateLimiting(builder);

        builder.Services.AddProblemDetails(options =>
        {
            options.CustomizeProblemDetails = context =>
                context.ProblemDetails.Extensions["traceId"] =
                    Activity.Current?.Id ?? context.HttpContext.TraceIdentifier;
        });
        builder.Services.AddExceptionHandler<ApiExceptionHandler>();
        builder.Services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"])
            .AddCheck<DatabaseHealthCheck>("database", tags: ["ready"], timeout: TimeSpan.FromSeconds(5));
        builder.Services.AddOpenApi();
    }

    internal static void ConfigurePipeline(WebApplication app)
    {
        app.UseForwardedHeaders();
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        if (!app.Environment.IsDevelopment())
        {
            app.UseHsts();
        }

        app.Use(async (context, next) =>
        {
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Cache-Control"] = "no-store";
            context.Response.Headers["X-Trace-Id"] = Activity.Current?.Id ?? context.TraceIdentifier;
            await next(context);
        });
        app.UseHttpsRedirection();
        app.UseRouting();
        app.UseRequestBodyLimits();
        app.UseAuthentication();
        app.UseRateLimiter();
        app.UseAuthorization();
        app.MapControllers();
        app.MapHealthChecks("/health/live", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains("live"),
            ResponseWriter = HealthResponseWriter.WriteAsync
        }).AllowAnonymous();
        app.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains("ready"),
            ResponseWriter = HealthResponseWriter.WriteAsync
        }).AllowAnonymous();
        if (app.Environment.IsDevelopment())
        {
            app.MapOpenApi().AllowAnonymous();
        }
    }

    private static void AddRateLimiting(WebApplicationBuilder builder)
    {
        IConfigurationSection limits = builder.Configuration.GetSection("RateLimiting");
        int loginPermits = limits.GetValue("LoginPermitsPerMinute", 10);
        int resetPermits = limits.GetValue("PasswordResetPermitsPer15Minutes", 5);
        int tokenPermits = limits.GetValue("AccountTokenPermitsPer15Minutes", 20);
        int assistantPermits = builder.Configuration.GetValue("Ai:Assistant:RequestsPerMinutePerUser", 6);
        int mfaPermits = limits.GetValue("MfaPermitsPer5Minutes", 10);
        int searchPermits = limits.GetValue("SearchPermitsPerMinute", 30);
        int operationPermits = limits.GetValue("DocumentOperationPermitsPerMinute", 20);
        int evaluationPermits = limits.GetValue("EvaluationPermitsPer10Minutes", 10);

        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(RateLimitPolicies.Login, context => Partition(context, loginPermits, TimeSpan.FromMinutes(1)));
            options.AddPolicy(RateLimitPolicies.PasswordReset, context => Partition(context, resetPermits, TimeSpan.FromMinutes(15)));
            options.AddPolicy(RateLimitPolicies.Tokens, context => Partition(context, tokenPermits, TimeSpan.FromMinutes(15)));
            // AI requests are expensive (GPU): limited per authenticated user (the API identity, never a client header).
            options.AddPolicy(RateLimitPolicies.Assistant, context => RateLimitPartition.GetFixedWindowLimiter(
                "user:" + (context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? context.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = assistantPermits, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            // Phase 5. MFA: per user when signed in, otherwise per address (the sign-in second step is anonymous).
            options.AddPolicy(RateLimitPolicies.Mfa, context => UserPartition(context, "mfa", mfaPermits, TimeSpan.FromMinutes(5)));
            options.AddPolicy(RateLimitPolicies.Search, context => UserPartition(context, "search", searchPermits, TimeSpan.FromMinutes(1)));
            options.AddPolicy(RateLimitPolicies.Operations, context => UserPartition(context, "operations", operationPermits, TimeSpan.FromMinutes(1)));
            options.AddPolicy(RateLimitPolicies.Evaluation, context => UserPartition(context, "evaluation", evaluationPermits, TimeSpan.FromMinutes(10)));
            options.OnRejected = async (context, cancellationToken) =>
            {
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retryAfter))
                {
                    context.HttpContext.Response.Headers.RetryAfter = ((int)retryAfter.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
                }

                await context.HttpContext.Response.WriteAsJsonAsync(new ProblemDetails
                {
                    Status = StatusCodes.Status429TooManyRequests,
                    Title = "Too many attempts. Wait a few minutes and try again.",
                    Extensions = { ["code"] = ErrorCodes.RateLimited }
                }, options: null, contentType: "application/problem+json", cancellationToken);
            };
        });
    }

    private static RateLimitPartition<string> UserPartition(HttpContext context, string name, int permits, TimeSpan window) =>
        RateLimitPartition.GetFixedWindowLimiter(
            name + ":" + (context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value is { } user
                ? "user:" + user
                : "ip:" + (context.Connection.RemoteIpAddress?.ToString() ?? "unknown")),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = window, QueueLimit = 0 });

    private static RateLimitPartition<string> Partition(HttpContext context, int permits, TimeSpan window) =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = window, QueueLimit = 0 });
}
