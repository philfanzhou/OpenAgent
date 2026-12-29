using System.Text.Json;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Router.Models;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Router.Routing;

internal sealed class AgentCatalogService(
    IAgentProviderRegistry providers,
    IEnumerable<IAgentAccessControl> accessControls) : IAgentCatalogService
{
    private readonly IReadOnlyList<IAgentAccessControl> _accessControls = accessControls.ToArray();

    public Task<IReadOnlyList<AgentCatalogEntry>> GetAuthorizedAsync(
        AgentProviderRequestContext requestContext,
        CancellationToken cancellationToken) =>
        GetAuthorizedAsync(requestContext, null, cancellationToken);

    private async Task<IReadOnlyList<AgentCatalogEntry>> GetAuthorizedAsync(
        AgentProviderRequestContext requestContext,
        string? requestedAgentId,
        CancellationToken cancellationToken)
    {
        List<AgentCatalogEntry> entries = [];
        AgentRoutingException? unavailable = null;
        bool hasAvailableProvider = false;
        foreach (IAgentProvider provider in providers.Providers)
        {
            if (requestContext.UserContext.Claims.ContainsKey(AgentClaimTypes.Agent)
                && provider is not OpenAgent.Router.Providers.OpenAgentEngineProvider) continue;
            AgentProviderCatalog catalog;
            try
            {
                catalog = await provider.GetAgentsAsync(
                    requestContext,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (
                exception is HttpRequestException or JsonException)
            {
                // A failed provider must not hide agents published by healthy providers.
                continue;
            }

            if (!catalog.IsAvailable)
            {
                continue;
            }

            hasAvailableProvider = true;

            // 显式选择只校验同名候选，避免其他可用条目掩盖目标的授权故障。
            IReadOnlyList<AgentSummary> authorized = catalog.Agents
                .Where(agent => !string.IsNullOrWhiteSpace(agent.AgentId)
                    && (requestedAgentId == null || string.Equals(
                        agent.AgentId, requestedAgentId, StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            if (authorized.Count == 0) continue;

            try
            {
                foreach (IAgentAccessControl accessControl in _accessControls)
                {
                    authorized = await accessControl.GetAuthorizedAgentsAsync(
                        requestContext.UserContext,
                        authorized,
                        cancellationToken).ConfigureAwait(false);
                }
            }
            catch (AgentRoutingException error) when (requestedAgentId == null
                && error.Code == RouterErrorCodes.AgentAuthorizationUnavailable)
            {
                unavailable ??= error;
                continue;
            }

            entries.AddRange(authorized.Select(agent => new AgentCatalogEntry(
                agent,
                provider.Id)));
        }

        if (!hasAvailableProvider)
        {
            throw ProviderUnavailable();
        }

        if (entries.Count == 0 && unavailable != null) throw unavailable;

        string? conflict = entries
            .GroupBy(entry => entry.Agent.AgentId, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() > 1)
            ?.Key;
        if (conflict != null)
        {
            throw new AgentRoutingException(
                StatusCodes.Status409Conflict,
                RouterErrorCodes.AgentIdConflict,
                $"Agent ID '{conflict}' is not unique");
        }

        return entries
            .OrderBy(entry => entry.Agent.AgentId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<AgentCatalogEntry> ResolveAsync(
        AgentProviderRequestContext requestContext,
        string agentId,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<AgentCatalogEntry> entries = await GetAuthorizedAsync(
            requestContext, agentId, cancellationToken).ConfigureAwait(false);
        return entries.SingleOrDefault() ?? throw new AgentRoutingException(
            StatusCodes.Status404NotFound,
            RouterErrorCodes.AgentNotFound,
            "Agent was not found");
    }

    private static AgentRoutingException ProviderUnavailable() => new(
        StatusCodes.Status503ServiceUnavailable,
        RouterErrorCodes.AgentProviderUnavailable,
        "Agent catalog is temporarily unavailable");
}
