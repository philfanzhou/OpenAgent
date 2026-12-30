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
            List<AgentSummary> matching = [];
            foreach (AgentSummary agent in catalog.Agents)
            {
                if (!string.IsNullOrWhiteSpace(agent.AgentId)
                    && (requestedAgentId == null || string.Equals(
                        agent.AgentId, requestedAgentId, StringComparison.OrdinalIgnoreCase)))
                {
                    matching.Add(agent);
                }
            }
            IReadOnlyList<AgentSummary> authorized = matching.ToArray();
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

            foreach (AgentSummary agent in authorized)
            {
                entries.Add(new AgentCatalogEntry(agent, provider.Id));
            }
        }

        if (!hasAvailableProvider)
        {
            throw ProviderUnavailable();
        }

        if (entries.Count == 0 && unavailable != null) throw unavailable;

        Dictionary<string, int>? agentCounts = null;
        foreach (AgentCatalogEntry entry in entries)
        {
            string id = entry.Agent.AgentId;
            agentCounts ??= new(StringComparer.OrdinalIgnoreCase);
            agentCounts[id] = agentCounts.TryGetValue(id, out int count) ? count + 1 : 1;
        }

        string? conflict = null;
        if (agentCounts is not null)
        {
            foreach (KeyValuePair<string, int> pair in agentCounts)
            {
                if (pair.Value > 1)
                {
                    conflict = pair.Key;
                    break;
                }
            }
        }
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
