using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Host.Endpoints;
using OpenAgent.Engine.Host.Endpoints.Admin.Mcp;
using OpenAgent.Engine.Host.Middleware;

namespace OpenAgent.Engine.Host.Security;

/// <summary>Settings and chat share the tenant's Agent visibility policy.</summary>
internal sealed class SettingsAccessFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        HttpContext context = invocation.HttpContext;
        HttpRequest request = context.Request;
        context.Response.Headers.CacheControl = "no-store";
        string tenant = AgentEndpointRequestMapper.RequireTenant(context);
        var user = context.GetAgentRequest().User;
        var roles = context.RequestServices.GetRequiredService<IRoleAccessStore>();
        CancellationToken ct = context.RequestAborted;
        bool admin = RoleAccessIdentity.ManagementIdentity(context.User, user) is { } identity
            && await roles.IsAdministratorAsync(tenant, identity, ct).ConfigureAwait(false);
        if (!HttpMethods.IsGet(request.Method) && !admin)
            return Results.Forbid();

        string? agentId = request.RouteValues["agentId"] as string
            ?? invocation.Arguments.OfType<McpToolEndpoints.Trial>().FirstOrDefault()?.AgentId
            ?? request.Query["agentId"].FirstOrDefault();
        if (agentId != null && (await roles.FindDeniedAgentsAsync(tenant, user.SsoIdentity, [agentId], ct)
                .ConfigureAwait(false)).Count != 0)
            return Results.Forbid();

        if (!HttpMethods.IsGet(request.Method)) return await next(invocation).ConfigureAwait(false);

        if (request.Path.StartsWithSegments("/api/v1/admin/agents") && !request.RouteValues.ContainsKey("agentId"))
        {
            var provider = context.RequestServices.GetRequiredService<IAgentConfigProvider>();
            var agents = await provider.ListAgentsAsync(tenant, ct).ConfigureAwait(false);
            var deniedAgents = await roles.FindDeniedAgentsAsync(tenant, user.SsoIdentity,
                agents.Select(a => a.AgentId).ToArray(), ct).ConfigureAwait(false);
            return Results.Ok(agents.Where(a => !deniedAgents.Contains(a.AgentId)).ToArray());
        }

        HashSet<string> ids = new(StringComparer.Ordinal);
        string? key;
        if (request.Path.StartsWithSegments("/api/v1/admin/llm"))
        {
            if (admin) return await next(invocation).ConfigureAwait(false);
            var models = context.RequestServices.GetRequiredService<IModelCatalog>();
            ids.UnionWith((await models.ListAsync(tenant, user, ct).ConfigureAwait(false)).Select(m => m.Id));
            key = request.RouteValues["id"] as string;
        }
        else
        {
            // MCP 和 Skill 端点根据资源的完整归属过滤，不能再按旧绑定二次裁剪。
            return await next(invocation).ConfigureAwait(false);
        }

        if (key != null)
            return ids.Contains(key) ? await next(invocation).ConfigureAwait(false) : Results.Forbid();

        object? result = await next(invocation).ConfigureAwait(false);
        var inner = (result as INestedHttpResult)?.Result ?? result;
        return (inner as IValueHttpResult)?.Value switch
        {
            IEnumerable<LlmProviderProfile> models => Results.Ok(models.Where(m => ids.Contains(m.Id))),
            _ when inner is IStatusCodeHttpResult { StatusCode: >= 400 } => result,
            _ => Results.Forbid()
        };
    }
}
