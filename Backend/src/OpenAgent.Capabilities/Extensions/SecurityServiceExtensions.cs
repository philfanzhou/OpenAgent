using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenAgent.Capabilities.Security;

namespace OpenAgent.Capabilities.Extensions;

internal static class SecurityServiceExtensions
{
    internal static IServiceCollection AddSecurityServices(this IServiceCollection services)
    {
        services.TryAddScoped<IAgentAuthorizationService, PlatformAgentAuthorizationService>();
        return services;
    }
}
