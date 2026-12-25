using Microsoft.Extensions.Configuration;
using OpenAgent.Contracts.Capabilities;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using OpenAgent.Capabilities.Email;
using OpenAgent.Capabilities.Plan;
using OpenAgent.Capabilities.UserProfile;

namespace OpenAgent.Capabilities.Extensions;

internal static class BuiltinCapabilityServiceExtensions
{
    internal static IServiceCollection AddBuiltinCapabilityServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ICapabilitySource, UserProfileCapabilitySource>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ICapabilitySource, PlanCapabilitySource>());
        services.AddEmailServices(configuration);
        return services;
    }
}
