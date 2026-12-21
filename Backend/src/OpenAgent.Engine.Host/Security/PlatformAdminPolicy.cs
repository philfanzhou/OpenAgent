using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Authorization.Policy;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Hosting.Errors;
using OpenAgent.Engine.Hosting.Security;

namespace OpenAgent.Engine.Host.Security;

internal static class PlatformAdminPolicy
{
    internal const string Name = "PlatformAdmin";

    private static readonly AssertionRequirement AdminRequirement = new(IsAdminAsync);

    internal static void AddPlatformAdminPolicy(this IServiceCollection services)
    {
        services.AddAuthorizationBuilder().AddPolicy(Name, policy =>
            policy.RequireAuthenticatedUser().AddRequirements(AdminRequirement));
        services.AddSingleton<IAuthorizationMiddlewareResultHandler, AdminResultHandler>();
    }

    private sealed class AdminResultHandler : IAuthorizationMiddlewareResultHandler
    {
        private readonly AuthorizationMiddlewareResultHandler _default = new();

        public Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy,
            PolicyAuthorizationResult result) =>
            result.Forbidden && policy.Requirements.Contains(AdminRequirement)
                ? AgentProblemDetails.WriteAsync(context, AgentProblemDetails.PermissionDenied(
                    "当前用户没有平台管理员权限。", context), context.RequestAborted)
                : _default.HandleAsync(next, context, policy, result);
    }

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
