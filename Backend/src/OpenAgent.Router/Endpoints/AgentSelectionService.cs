using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;
using OpenAgent.Router.Models;
using OpenAgent.Router.Options;

namespace OpenAgent.Router.Endpoints;

internal sealed class AgentSelectionService(
    IAgentCatalogService catalog,
    IConversationProviderResolver conversations,
    IIntentAgentSelector intentAgentSelector,
    IAgentUserContext userContext,
    IOptions<IntentRecognitionOptions> options) : IAgentSelectionService
{
    private readonly IntentRecognitionOptions _options = options.Value;

    public async Task<AgentSelection?> SelectAsync(
        string message,
        string? conversationId,
        string? explicitAgentId,
        CancellationToken cancellationToken,
        string? authenticationToken = null,
        string? llmProfileId = null)
    {
        if (string.IsNullOrWhiteSpace(userContext.TenantId))
        {
            throw new AgentRoutingException(
                StatusCodes.Status400BadRequest,
                RouterErrorCodes.InvalidTenant,
                "Tenant ID is required");
        }

        AgentProviderRequestContext requestContext = new(
            userContext,
            authenticationToken,
            llmProfileId);
        ConversationProviderAffinity? affinity = string.IsNullOrWhiteSpace(conversationId)
            ? null
            : await conversations.ResolveAsync(
                requestContext,
                conversationId,
                cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(explicitAgentId))
        {
            AgentCatalogEntry entry = await catalog.ResolveAsync(
                requestContext,
                explicitAgentId,
                cancellationToken).ConfigureAwait(false);
            if (affinity != null
                && !string.Equals(
                    affinity.ProviderId,
                    entry.ProviderId,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new AgentRoutingException(
                    StatusCodes.Status409Conflict,
                    RouterErrorCodes.ConversationProviderMismatch,
                    "Agent does not belong to the Conversation Provider");
            }

            affinity = await EnsureConversationBindingAsync(
                requestContext,
                conversationId,
                affinity,
                entry.ProviderId,
                cancellationToken).ConfigureAwait(false);
            AgentSelection selection = new(entry.Agent.AgentId, entry.ProviderId, affinity?.EngineId);
            RouterMeter.RecordProviderSelection("explicit");
            return selection;
        }

        if (affinity != null)
        {
            AgentSelection selection = new(null, affinity.ProviderId, affinity.EngineId);
            RouterMeter.RecordProviderSelection("conversation");
            return selection;
        }

        IReadOnlyList<AgentCatalogEntry> entries = await catalog.GetAuthorizedAsync(
            requestContext, cancellationToken).ConfigureAwait(false);
        (AgentCatalogEntry? Entry, string Source) decision = await SelectNewAsync(
            requestContext, message, entries, cancellationToken).ConfigureAwait(false);
        if (decision.Entry == null)
        {
            RouterMeter.RecordProviderSelection("unavailable");
            return null;
        }

        affinity = await EnsureConversationBindingAsync(requestContext, conversationId, affinity,
            decision.Entry.ProviderId, cancellationToken).ConfigureAwait(false);
        RouterMeter.RecordProviderSelection(decision.Source);
        return new AgentSelection(decision.Entry.Agent.AgentId, decision.Entry.ProviderId, affinity?.EngineId);
    }

    private async Task<(AgentCatalogEntry? Entry, string Source)> SelectNewAsync(
        AgentProviderRequestContext requestContext,
        string message,
        IReadOnlyList<AgentCatalogEntry> entries,
        CancellationToken cancellationToken)
    {
        List<AgentCatalogEntry> candidateList = new(entries.Count);
        foreach (AgentCatalogEntry entry in entries)
        {
            if (!string.Equals(
                entry.Agent.AgentId,
                _options.AgentId,
                StringComparison.OrdinalIgnoreCase))
            {
                candidateList.Add(entry);
            }
        }
        AgentCatalogEntry[] candidates = candidateList.ToArray();
        if (_options.Enabled)
        {
            AgentSummary[] agentCandidates = new AgentSummary[candidates.Length];
            for (int i = 0; i < candidates.Length; i++)
            {
                agentCandidates[i] = candidates[i].Agent;
            }
            string? selectedAgentId = await intentAgentSelector.SelectAsync(
                requestContext,
                message,
                agentCandidates,
                cancellationToken).ConfigureAwait(false);
            AgentCatalogEntry? selected = FindByAgentId(candidates, selectedAgentId);
            if (selected != null)
            {
                return (selected, "intent");
            }
        }

        AgentCatalogEntry? fallback = string.IsNullOrWhiteSpace(_options.FallbackAgentId)
            ? null
            : FindByAgentId(candidates, _options.FallbackAgentId);
        return (fallback, fallback == null ? "unavailable" : "fallback");
    }

    private static AgentCatalogEntry? FindByAgentId(AgentCatalogEntry[] candidates, string? agentId)
    {
        for (int i = 0; i < candidates.Length; i++)
        {
            if (string.Equals(candidates[i].Agent.AgentId, agentId, StringComparison.OrdinalIgnoreCase))
            {
                return candidates[i];
            }
        }

        return null;
    }

    private async Task<ConversationProviderAffinity?> EnsureConversationBindingAsync(
        AgentProviderRequestContext requestContext,
        string? conversationId,
        ConversationProviderAffinity? affinity,
        string providerId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(conversationId) || affinity != null)
        {
            return affinity;
        }

        ConversationProviderAffinity bound = await conversations.BindPendingAsync(
            requestContext,
            conversationId,
            providerId,
            cancellationToken).ConfigureAwait(false);
        if (!string.Equals(bound.ProviderId, providerId, StringComparison.OrdinalIgnoreCase))
        {
            throw new AgentRoutingException(
                StatusCodes.Status409Conflict,
                RouterErrorCodes.ConversationProviderMismatch,
                "Conversation was concurrently bound to another Provider");
        }
        return bound;
    }
}
