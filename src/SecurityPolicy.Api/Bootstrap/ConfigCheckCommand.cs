using System.Reflection;
using Microsoft.Extensions.Configuration.UserSecrets;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Infrastructure.Email;

namespace SecurityPolicy.Api.Bootstrap;

/// <summary>
/// Prints which configuration the API actually loads (presence and validity only, never values) so scripts can
/// verify that keys they wrote to User Secrets are the keys the API reads. Does not touch the database or SMTP.
/// Exit codes: 0 report produced; 6 --require-email was given and email configuration is incomplete.
/// </summary>
public static class ConfigCheckCommand
{
    public const string Name = "check-config";

    public static int Run(string[] args, TextWriter output, string? environmentName = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory,
            ApplicationName = typeof(Program).Assembly.GetName().Name,
            EnvironmentName = environmentName
        });
        IConfiguration configuration = builder.Configuration;
        string? userSecretsId = typeof(Program).Assembly.GetCustomAttribute<UserSecretsIdAttribute>()?.UserSecretsId;
        EmailOptions email = configuration.GetSection(EmailOptions.SectionName).Get<EmailOptions>() ?? new EmailOptions();
        IReadOnlyList<string> issues = email.Validate();
        bool emailComplete = email.Enabled && email.HasRequiredValues && !issues.Any(email.IsBlocking);
        var app = configuration.GetSection(ApplicationOptions.SectionName).Get<ApplicationOptions>() ?? new ApplicationOptions();

        output.WriteLine("Security Policy Intelligence — API configuration check (values are never printed)");
        output.WriteLine($"  Environment:                {builder.Environment.EnvironmentName}");
        output.WriteLine($"  UserSecretsId:              {userSecretsId ?? "(none)"}");
        output.WriteLine($"  User Secrets source:        {(BootstrapCommand.IsUserSecretsSourceRegistered(builder.Configuration) ? "registered" : "NOT registered")}");
        output.WriteLine($"  ConnectionStrings:Database: {Presence(configuration.GetConnectionString("Database"))}");
        output.WriteLine($"  App:PublicBaseUrl:          {(ApplicationOptions.IsValidPublicBaseUrl(app) ? app.PublicBaseUrl : "missing or invalid")}");
        output.WriteLine($"  Email:Enabled:              {email.Enabled}");
        output.WriteLine($"  Email:Host / Port:          {email.Host}:{email.Port} (STARTTLS)");
        output.WriteLine($"  Email:Username:             {Presence(email.Username)}");
        output.WriteLine($"  Email:Password:             {Presence(email.Password)}");
        output.WriteLine($"  Email:FromAddress:          {(string.IsNullOrWhiteSpace(email.FromAddress) ? "missing" : email.FromAddress)}");
        output.WriteLine($"  Email:FromName:             {email.FromName}");
        output.WriteLine($"  Email configuration:        {(emailComplete ? "COMPLETE" : "INCOMPLETE")}");
        foreach (string issue in issues)
        {
            output.WriteLine($"    - {issue}");
        }

        return args.Contains("--require-email", StringComparer.OrdinalIgnoreCase) && !emailComplete ? 6 : 0;
    }

    private static string Presence(string? value) => string.IsNullOrWhiteSpace(value) ? "missing" : "present";
}
