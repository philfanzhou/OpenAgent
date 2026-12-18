using Microsoft.AspNetCore.Authorization;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Hosting.Security;

namespace OpenAgent.Engine.Host.Security;

internal static class PlatformAdminPolicy
{
    internal const string Name = "PlatformAdmin";

    internal static void AddPlatformAdminPolicy(this IServiceCollection services) =>
        services.AddAuthorizationBuilder().AddPolicy(Name, policy =>
            policy.RequireAuthenticatedUser().RequireAssertion(IsAdminAsync));

    // Authorization middleware runs before endpoint binding and the execution context middleware.
    private static async Task<bool> IsAdminAsync(AuthorizationHandlerContext authorization)
    {
        if (authorization.Resource is not HttpContext context) return false;
        context.Response.Headers.CacheControl = "no-store";
        if (authorization.User.Identity?.IsAuthenticated != true) return false;
        string? tenant = TenantIdentityResolver.ResolveClaimsOnly(authorization.User);
        if (string.IsNullOrWhiteSpace(tenant)) return false;
        var (sso, basic) = RoleAccessIdentity.Resolve(authorization.User, tenant);
        if ((sso ?? basic) is not { } identity) return false;
        var role = await context.RequestServices.GetRequiredService<IRoleAccessStore>()
            .GetAssignedRoleAsync(tenant, identity, context.RequestAborted).ConfigureAwait(false);
        return role?.IsAdministrator == true;
    }
}
