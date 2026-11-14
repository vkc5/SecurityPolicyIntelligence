using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Infrastructure.Persistence;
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

        services.AddDbContext<ApplicationDbContext>(options =>
            options.UseNpgsql(connectionString, provider => provider.CommandTimeout(10)));
        services.AddScoped<IDatabaseReadiness, DatabaseReadiness>();
        return services;
    }
}
