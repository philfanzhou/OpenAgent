using Microsoft.AspNetCore.Mvc;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Host.Endpoints;
using OpenAgent.Engine.Host.Middleware;

namespace OpenAgent.Engine.Host.Endpoints.Agents;

internal static class AgentCatalogEndpoints
{
    internal static void MapAgentCatalog(this RouteGroupBuilder group)
    {
        group.MapGet("/agents", ExecuteAsync)
            .WithName("ListAgents")
            .WithTags("Agent");
    }

    private static async Task<IReadOnlyList<AgentSummary>> ExecuteAsync(
        [FromServices] IAgentConfigProvider configProvider,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        string tenantId = AgentEndpointRequestMapper.RequireTenant(context);
        IReadOnlyList<AgentSummary> agents = await configProvider.ListAgentsAsync(tenantId, cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyList<string> denied = await roles.FindDeniedAgentsAsync(
            tenantId, context.GetAgentRequest().User.PlatformIdentity, agents.Select(agent => agent.AgentId).ToArray(),
            cancellationToken).ConfigureAwait(false);
        HashSet<string> deniedIds = denied.ToHashSet(StringComparer.Ordinal);
        return agents.Where(agent => !deniedIds.Contains(agent.AgentId)).ToArray();
    }
}
