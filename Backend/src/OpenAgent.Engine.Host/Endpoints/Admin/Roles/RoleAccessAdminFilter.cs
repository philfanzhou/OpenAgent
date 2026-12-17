using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Host.Security;
using OpenAgent.Engine.Hosting.Errors;

namespace OpenAgent.Engine.Host.Endpoints.Admin.Roles;

internal sealed class RoleAccessAdminFilter(IRoleAccessStore roles) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        HttpContext context = invocation.HttpContext;
        context.Response.Headers.CacheControl = "no-store";
        IAgentUserContext user = context.GetAgentRequest().User;
        if (user is { IsAuthenticated: true, TenantId: { } tenantId }
            && (RoleAccessIdentity.IsBasicAdministrator(context.User, tenantId)
                || user.SsoIdentity is { } identity
                && await roles.IsAdministratorAsync(tenantId, identity, context.RequestAborted).ConfigureAwait(false)))
        {
            return await next(invocation).ConfigureAwait(false);
        }

        return TypedResults.Problem(AgentProblemDetails.PermissionDenied(
            "Agent role management requires the tenant's role administrator.", context));
    }
}
