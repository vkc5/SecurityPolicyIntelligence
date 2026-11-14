using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Infrastructure.Persistence;

namespace SecurityPolicy.Infrastructure.Services;

internal sealed class DatabaseReadiness(ApplicationDbContext dbContext) : IDatabaseReadiness
{
    public Task<bool> CanConnectAsync(CancellationToken cancellationToken) =>
        dbContext.Database.CanConnectAsync(cancellationToken);
}
