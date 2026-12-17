using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Host.Endpoints;
using OpenAgent.Engine.Host.Endpoints.Admin.Mcp;
using OpenAgent.Engine.Host.Middleware;

namespace OpenAgent.Engine.Host.Security;

internal sealed record SettingsVisibility(HashSet<string> DeniedAgents);

/// <summary>Settings and chat share the tenant's Agent visibility policy.</summary>
internal sealed class SettingsAccessFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        HttpContext context = invocation.HttpContext;
        HttpRequest request = context.Request;
        context.Response.Headers.CacheControl = "no-store";
        bool admin = context.User.IsInRole("Admin");
        if (!HttpMethods.IsGet(request.Method) && !admin)
            return Results.Forbid();

        string tenant = AgentEndpointRequestMapper.RequireTenant(context);
        var user = context.GetAgentRequest().User;
        var roles = context.RequestServices.GetRequiredService<IRoleAccessStore>();
        CancellationToken ct = context.RequestAborted;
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
            bool mcp = request.Path.StartsWithSegments("/api/v1/admin/mcp");
            if (!mcp && !request.Path.StartsWithSegments("/api/v1/admin/skills"))
                return await next(invocation).ConfigureAwait(false);
            key = request.RouteValues[mcp ? "id" : "skillId"] as string;
            // Read bindings once without resolving credentials for every Agent.
            var repository = context.RequestServices.GetRequiredService<IAgentConfigRepository>();
            var agents = await repository.ListAsync(tenant, ct).ConfigureAwait(false);
            var denied = await roles.FindDeniedAgentsAsync(tenant, user.SsoIdentity,
                agents.Select(a => a.AgentId).ToArray(), ct).ConfigureAwait(false);
            var visibility = new SettingsVisibility(denied.ToHashSet(StringComparer.Ordinal));
            context.Features.Set(visibility);
            if (admin && denied.Count == 0) return await next(invocation).ConfigureAwait(false);
            foreach (var agent in agents)
            {
                if (agent.TenantId != tenant || visibility.DeniedAgents.Contains(agent.AgentId)) continue;
                ids.UnionWith(mcp ? agent.Config.Mcp.EnabledServerIds : agent.Config.Skills.EnabledSkills);
            }
        }

        if (key != null)
            return ids.Contains(key) ? await next(invocation).ConfigureAwait(false) : Results.Forbid();

        object? result = await next(invocation).ConfigureAwait(false);
        var inner = (result as INestedHttpResult)?.Result ?? result;
        return (inner as IValueHttpResult)?.Value switch
        {
            IEnumerable<McpServerConfig> servers => Results.Ok(servers.Where(s => ids.Contains(s.Name))),
            IEnumerable<SkillInstanceConfig> skills => Results.Ok(skills.Where(s => ids.Contains(s.Id))),
            IEnumerable<LlmProviderProfile> models => Results.Ok(models.Where(m => ids.Contains(m.Id))),
            _ when inner is IStatusCodeHttpResult { StatusCode: >= 400 } => result,
            _ => Results.Forbid()
        };
    }
}
