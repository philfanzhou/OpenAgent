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
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var agents = await configProvider.ListAgentsAsync(
            AgentEndpointRequestMapper.RequireTenant(context),
            cancellationToken).ConfigureAwait(false);
        var boundary = context.RequestServices.GetService<IAgentAccessBoundary>();
        return boundary == null ? agents : agents.Where(a =>
            boundary.Allows(context.GetAgentRequest().User, a.AgentId)).ToArray();
    }
}
