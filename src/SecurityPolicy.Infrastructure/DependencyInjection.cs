using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Common;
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

        // A scoped factory gives audit writes their own context while request services share one.
        services.AddDbContextFactory<ApplicationDbContext>(options =>
            options.UseNpgsql(connectionString, provider => provider.CommandTimeout(10)), ServiceLifetime.Scoped);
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

        services.AddSingleton<IProcessingSignal, ProcessingSignal>();
        services.AddScoped<IProcessingJobQueue, ProcessingJobQueue>();
        services.AddSingleton<IDocumentTextExtractor, PdfTextExtractor>();
        services.AddSingleton<IDocumentTextExtractor, DocxTextExtractor>();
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
        // Email is optional: missing or invalid settings never block startup; sends report NotConfigured.
        services.AddOptions<EmailOptions>().BindConfiguration(EmailOptions.SectionName);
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
