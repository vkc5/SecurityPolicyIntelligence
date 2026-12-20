using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Ai;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Application.Indexing;
using SecurityPolicy.Application.Retrieval;
using SecurityPolicy.Infrastructure.Ai;
using SecurityPolicy.Application.Processing;
using SecurityPolicy.Domain.Identity;
using SecurityPolicy.Infrastructure.Email;
using SecurityPolicy.Infrastructure.Persistence;
using SecurityPolicy.Infrastructure.Processing;
using SecurityPolicy.Infrastructure.Services;

namespace SecurityPolicy.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        string? connectionString = configuration.GetConnectionString("Database");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("Configure ConnectionStrings:Database using API User Secrets or environment variables.");
        }

        try
        {
            var parsed = new NpgsqlConnectionStringBuilder(connectionString);
            if (string.IsNullOrWhiteSpace(parsed.Host) || string.IsNullOrWhiteSpace(parsed.Database) ||
                string.IsNullOrWhiteSpace(parsed.Username) || string.IsNullOrWhiteSpace(parsed.Password))
            {
                throw new ArgumentException();
            }
        }
        catch (ArgumentException)
        {
            throw new InvalidOperationException("ConnectionStrings:Database requires a valid host, database, username and password.");
        }

        // One data source per host for EF Core and the raw-SQL search primitives, with the pgvector type registered
        // (Phase 4). It is disposed with the host, which closes its pooled connections.
        services.AddSingleton(_ =>
        {
            var builder = new NpgsqlDataSourceBuilder(connectionString);
            builder.UseVector();
            return builder.Build();
        });

        // A scoped factory gives audit writes their own context while request services share one. EF Core builds one
        // internal service provider per data source: one per process in production. Only test runs that start many
        // hosts exceed EF's threshold of twenty, so that diagnostic is logged rather than thrown.
        services.AddDbContextFactory<ApplicationDbContext>((provider, options) => options
                .UseNpgsql(provider.GetRequiredService<NpgsqlDataSource>(), npgsql => npgsql.CommandTimeout(10).UseVector())
                .ConfigureWarnings(warnings => warnings.Log(CoreEventId.ManyServiceProvidersCreatedWarning)),
            ServiceLifetime.Scoped);
        services.AddScoped(provider => provider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext());
        services.AddScoped<IApplicationDbContext>(provider => provider.GetRequiredService<ApplicationDbContext>());
        services.AddScoped<IDatabaseReadiness, DatabaseReadiness>();

        BindOptions(services);
        AddIdentity(services, configuration);

        services.AddScoped<IAuditStore, AuditStore>();
        services.AddSingleton<IDocumentStorage, LocalDocumentStorage>();
        services.AddSingleton<EmailQueue>();
        services.AddSingleton<IEmailQueue>(provider => provider.GetRequiredService<EmailQueue>());
        services.AddHostedService<EmailDispatchWorker>();
        services.AddSingleton<IEmailSender, SmtpEmailSender>();
        services.AddScoped<IEmailDiagnostics, EmailDiagnostics>();

        // Phase 5: MFA key protection and local malware scanning (ClamAV only when enabled and loopback).
        services.AddSingleton<Application.Auth.IMfaSecretProtector, Security.DataProtectionMfaSecretProtector>();
        bool scanningEnabled = configuration.GetValue<bool>($"{Application.Security.MalwareScanningOptions.SectionName}:Enabled");
        if (scanningEnabled)
        {
            services.TryAddSingleton<Application.Security.IMalwareScanner, Security.ClamAvScanner>();
        }
        else
        {
            services.TryAddSingleton<Application.Security.IMalwareScanner, Security.DisabledMalwareScanner>();
        }

        services.AddSingleton<IProcessingSignal, ProcessingSignal>();
        services.AddScoped<IProcessingJobQueue, ProcessingJobQueue>();
        services.AddSingleton<IDocumentTextExtractor, PdfTextExtractor>();
        services.AddSingleton<IDocumentTextExtractor, DocxTextExtractor>();
        services.AddSingleton<IOcrEngine, LocalOcrEngine>();
        AddAi(services, configuration);
        return services;
    }

    /// <summary>
    /// Phase 4 AI services. Providers are chosen from configuration: Ollama (local runtime, default) or the
    /// deterministic test providers (automated tests only, rejected by validation unless explicitly allowed).
    /// The HTTP handler ignores system proxies and redirects, so prompts go only to the configured endpoint.
    /// </summary>
    private static void AddAi(IServiceCollection services, IConfiguration configuration)
    {
        AiOptions ai = configuration.GetSection(AiOptions.SectionName).Get<AiOptions>() ?? new AiOptions();
        services.AddHttpClient<OllamaClient>(http =>
            {
                http.BaseAddress = new Uri(ai.Ollama.BaseUrl.TrimEnd('/') + "/");
                http.Timeout = Timeout.InfiniteTimeSpan; // per-request timeouts are applied by the client
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
            .SetHandlerLifetime(TimeSpan.FromMinutes(10));

        if (ai.Embedding.Provider == AiOptions.TestProvider)
        {
            services.AddSingleton<TestEmbeddingProvider>();
            services.AddSingleton<IEmbeddingProvider>(provider => provider.GetRequiredService<TestEmbeddingProvider>());
        }
        else
        {
            services.AddScoped<IEmbeddingProvider, OllamaEmbeddingProvider>();
        }

        // Generation backends (selected per operation by the generation router from the runtime settings). The local
        // provider is always available; the external provider is used only when an administrator activated Hybrid AI
        // (or chose it for an evaluation run).
        services.AddScoped<IGenerationProvider, OllamaChatProvider>();
        if (ai.Generation.Provider == AiOptions.TestProvider)
        {
            services.AddSingleton<TestChatProvider>();
            services.AddSingleton<IGenerationProvider>(provider => provider.GetRequiredService<TestChatProvider>());
        }

        // Hybrid AI: DeepSeek over HTTPS. Redirects are not followed (the bearer token must only go to the configured
        // endpoint) and logged headers are redacted.
        services.AddHttpClient<DeepSeekClient>(http =>
            {
                http.BaseAddress = new Uri(ai.DeepSeek.BaseUrl.TrimEnd('/') + "/");
                http.Timeout = Timeout.InfiniteTimeSpan; // per-request timeouts are applied by the client
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
            .RedactLoggedHeaders(_ => true)
            .SetHandlerLifetime(TimeSpan.FromMinutes(10));
        services.AddScoped<IGenerationProvider, DeepSeekChatProvider>();
        services.AddScoped<IDeepSeekProbe, DeepSeekConnectionProbe>();
        services.AddScoped<IAiUsageLedger, AiUsageLedger>();

        if (ai.Embedding.Provider == AiOptions.TestProvider && ai.Generation.Provider == AiOptions.TestProvider)
        {
            services.AddSingleton<IAiHealthProbe, TestHealthProbe>();
        }
        else
        {
            services.AddScoped<IAiHealthProbe, OllamaHealthProbe>();
        }

        services.AddSingleton<ISearchIndex, PostgresSearchIndex>();
        services.AddScoped<IEmbeddingJobQueue, EmbeddingJobQueue>();
        services.AddSingleton<IEmbeddingSignal, EmbeddingSignal>();
        services.AddSingleton<Application.Evaluation.IEvaluationSignal, EvaluationSignal>();
    }

    /// <summary>Hosts the Phase 4 background workers (embedding indexing and conversation retention).</summary>
    public static IServiceCollection AddAiWorkers(this IServiceCollection services)
    {
        services.AddHostedService<EmbeddingIndexingWorker>();
        services.AddHostedService<ConversationRetentionWorker>();
        services.AddHostedService<EvaluationWorker>();
        return services;
    }

    /// <summary>Hosts the background document-processing worker (called by the API composition root).</summary>
    public static IServiceCollection AddDocumentProcessingWorker(this IServiceCollection services)
    {
        services.AddHostedService<DocumentProcessingWorker>();
        return services;
    }

    private static void BindOptions(IServiceCollection services)
    {
        services.AddOptions<ApplicationOptions>().BindConfiguration(ApplicationOptions.SectionName)
            .ValidateDataAnnotations()
            .Validate(ApplicationOptions.IsValidPublicBaseUrl, "App:PublicBaseUrl must be the HTTPS origin of the MVC site (e.g. https://localhost:7001).")
            .ValidateOnStart();
        services.AddOptions<SessionOptions>().BindConfiguration(SessionOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<AccountTokenOptions>().BindConfiguration(AccountTokenOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<DocumentOptions>().BindConfiguration(DocumentOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.AddSingleton<IValidateOptions<DocumentProcessingOptions>, DocumentProcessingOptionsValidator>();
        services.AddOptions<DocumentProcessingOptions>().BindConfiguration(DocumentProcessingOptions.SectionName).ValidateOnStart();
        services.AddOptions<DocumentStorageOptions>().BindConfiguration(DocumentStorageOptions.SectionName);
        services.AddSingleton<IValidateOptions<AiOptions>, AiOptionsValidator>();
        services.AddOptions<AiOptions>().BindConfiguration(AiOptions.SectionName).ValidateOnStart();
        // Email is optional: missing or invalid settings never block startup; sends report NotConfigured.
        services.AddOptions<EmailOptions>().BindConfiguration(EmailOptions.SectionName);
        services.AddOptions<Application.Security.MalwareScanningOptions>().BindConfiguration(Application.Security.MalwareScanningOptions.SectionName)
            .Validate(o => !o.Enabled || Security.ClamAvScanner.IsLoopback(o.Host), "MalwareScanning:Host must be a loopback address (files must not leave this host).")
            .ValidateOnStart();
        services.AddOptions<Application.Evaluation.EvaluationOptions>().BindConfiguration(Application.Evaluation.EvaluationOptions.SectionName);
        services.AddOptions<Application.Auth.MfaOptions>().BindConfiguration(Application.Auth.MfaOptions.SectionName);
        services.AddOptions<Application.Search.SearchOptions>().BindConfiguration(Application.Search.SearchOptions.SectionName);
    }

    private static void AddIdentity(IServiceCollection services, IConfiguration configuration)
    {
        services.AddIdentityCore<ApplicationUser>(options =>
            {
                options.User.RequireUniqueEmail = true;
                options.Password.RequiredLength = 12;
                options.Password.RequireDigit = true;
                options.Password.RequireLowercase = true;
                options.Password.RequireUppercase = true;
                options.Password.RequireNonAlphanumeric = true;
                options.Password.RequiredUniqueChars = 4;
                options.Lockout.AllowedForNewUsers = true;
                options.Lockout.MaxFailedAccessAttempts = 5;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
                options.SignIn.RequireConfirmedEmail = false;
            })
            .AddRoles<ApplicationRole>()
            .AddEntityFrameworkStores<ApplicationDbContext>()
            .AddDefaultTokenProviders()
            .AddTokenProvider<InvitationTokenProvider>(AccountTokenOptions.InvitationProvider);

        var tokens = configuration.GetSection(AccountTokenOptions.SectionName).Get<AccountTokenOptions>() ?? new AccountTokenOptions();
        services.Configure<DataProtectionTokenProviderOptions>(options =>
            options.TokenLifespan = TimeSpan.FromHours(tokens.DefaultLifetimeHours));
        services.Configure<InvitationTokenProviderOptions>(options =>
            options.TokenLifespan = TimeSpan.FromHours(tokens.InvitationLifetimeHours));
    }
}
