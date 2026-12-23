using Microsoft.AspNetCore.Mvc;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Engine.Host.Endpoints;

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
        if (context.RequestServices.GetService<IAgentAccessBoundary>() is { } boundary)
            agents = agents.Where(agent => boundary.Allows(context.GetAgentRequest().User, agent.AgentId)).ToArray();
        return await AgentAccess.FilterAsync(context, roles, agents, cancellationToken).ConfigureAwait(false);
    }
}
