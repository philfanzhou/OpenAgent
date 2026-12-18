using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenAgent.Capabilities.Security;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Capabilities.Extensions;

internal static class SecurityServiceExtensions
{
    internal static IServiceCollection AddSecurityServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AgentAuthorizationOptions>(configuration.GetSection("Authorization"));
        services.TryAddScoped<IAgentAuthorizationService>(provider =>
            provider.GetRequiredService<IOptions<AgentAuthorizationOptions>>().Value.Mode == AgentAuthorizationMode.Platform
                ? new PlatformAgentAuthorizationService(provider.GetRequiredService<IRoleAccessStore>())
                : new AllowAllAgentAuthorizationService());
        services.TryAddScoped<AgentAuthorizationGate>();
        return services;
    }
}
