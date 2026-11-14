using Microsoft.Extensions.DependencyInjection;

namespace SecurityPolicy.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        // Future application use cases are registered here.
        return services;
    }
}
