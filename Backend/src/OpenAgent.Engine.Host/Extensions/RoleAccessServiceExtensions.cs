using OpenAgent.Engine.Host.Security;

namespace OpenAgent.Engine.Host.Extensions;

internal static class RoleAccessServiceExtensions
{
    internal static IServiceCollection AddRoleAccessAdministration(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<RoleAccessOptions>()
            .Bind(configuration.GetSection(RoleAccessOptions.SectionName))
            .Validate(options => options.HasValidBootstrapAdmins(),
                "Each RoleAccess:BootstrapAdmins entry must specify a valid TenantId, Issuer, and Subject.")
            .ValidateOnStart();
        return services;
    }
}
