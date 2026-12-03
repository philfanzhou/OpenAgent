using Microsoft.Extensions.Options;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Host.Security;
using OpenAgent.Engine.Hosting.Errors;

namespace OpenAgent.Engine.Host.Endpoints.Admin.Roles;

internal sealed class RoleAccessAdminFilter(IOptions<RoleAccessOptions> options) : IEndpointFilter
{
    public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        HttpContext context = invocation.HttpContext;
        context.Response.Headers.CacheControl = "no-store";
        return options.Value.CanManage(context.GetAgentRequest().User)
            ? next(invocation)
            : ValueTask.FromResult<object?>(TypedResults.Problem(AgentProblemDetails.PermissionDenied(
                "Agent role management requires an administrator configured in OpenAgent.", context)));
    }
}
