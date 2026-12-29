using OpenAgent.Router.Models;
using OpenAgent.Router.Providers;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Router.Routing;

internal sealed class ConversationProviderResolver(
    IAgentProviderRegistry providers,
    IConversationProviderStore store) : IConversationProviderResolver
{
    public async Task<ConversationProviderAffinity?> ResolveAsync(
        AgentProviderRequestContext requestContext,
        string conversationId,
        CancellationToken cancellationToken)
    {
        string tenantId = AffinityPartition(requestContext);
        ConversationProviderAffinity? affinity = await store.GetAsync(
            tenantId,
            conversationId,
            cancellationToken).ConfigureAwait(false);
        if (affinity != null)
        {
            return await ResolveKnownAsync(
                requestContext,
                conversationId,
                affinity,
                cancellationToken).ConfigureAwait(false);
        }

        return await DiscoverAsync(
            requestContext,
            conversationId,
            cancellationToken).ConfigureAwait(false);
    }

    public Task<ConversationProviderAffinity> BindPendingAsync(
        AgentProviderRequestContext requestContext,
        string conversationId,
        string providerId,
        CancellationToken cancellationToken)
    {
        string partition = AffinityPartition(requestContext);
        string? engineId = providers.TryGet(providerId, out IAgentProvider? provider)
            && provider is OpenAgentEngineProvider engine
            ? engine.Discovery?.SelectOverflowEngine(requestContext.UserContext.TenantId!, conversationId) : null;
        return store.BindAsync(
            partition,
            conversationId,
            new ConversationProviderAffinity(providerId, ConversationAffinityState.Pending, engineId),
            cancellationToken);
    }

    private async Task<ConversationProviderAffinity> ResolveKnownAsync(
        AgentProviderRequestContext requestContext,
        string conversationId,
        ConversationProviderAffinity affinity,
        CancellationToken cancellationToken)
    {
        string tenantId = AffinityPartition(requestContext);
        if (!providers.TryGet(affinity.ProviderId, out IAgentProvider? provider)
            || provider == null || (requestContext.UserContext.Claims.ContainsKey(AgentClaimTypes.Agent)
                && provider is not OpenAgentEngineProvider))
        {
            throw ProviderUnavailable();
        }

        AgentProviderConversationStatus resolution = await ResolveProviderAsync(
            provider,
            requestContext,
            conversationId,
            cancellationToken, affinity.EngineId).ConfigureAwait(false);
        if (resolution == AgentProviderConversationStatus.Found)
        {
            if (affinity.State != ConversationAffinityState.Confirmed)
            {
                affinity = affinity with { State = ConversationAffinityState.Confirmed };
                await store.SetAsync(
                    tenantId,
                    conversationId,
                    affinity,
                    cancellationToken).ConfigureAwait(false);
            }

            return affinity;
        }

        if (resolution == AgentProviderConversationStatus.Unavailable)
        {
            throw ProviderUnavailable();
        }

        if (resolution == AgentProviderConversationStatus.Forbidden)
        {
            throw ConversationNotFound();
        }

        if (affinity.State == ConversationAffinityState.Pending)
        {
            return affinity;
        }

        ConversationProviderAffinity? migrated = await DiscoverAsync(
            requestContext,
            conversationId,
            cancellationToken,
            affinity.ProviderId).ConfigureAwait(false);
        return migrated ?? throw ConversationNotFound();
    }

    private async Task<ConversationProviderAffinity?> DiscoverAsync(
        AgentProviderRequestContext requestContext,
        string conversationId,
        CancellationToken cancellationToken,
        string? excludedProviderId = null)
    {
        string tenantId = AffinityPartition(requestContext);
        List<string> owners = [];
        bool unavailable = false;
        bool forbidden = false;
        foreach (IAgentProvider provider in providers.Providers)
        {
            if (requestContext.UserContext.Claims.ContainsKey(AgentClaimTypes.Agent)
                && provider is not OpenAgentEngineProvider) continue;
            if (string.Equals(provider.Id, excludedProviderId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            AgentProviderConversationStatus resolution = await ResolveProviderAsync(
                provider,
                requestContext,
                conversationId,
                cancellationToken).ConfigureAwait(false);
            switch (resolution)
            {
                case AgentProviderConversationStatus.Found:
                    owners.Add(provider.Id);
                    break;
                case AgentProviderConversationStatus.Forbidden:
                    forbidden = true;
                    break;
                case AgentProviderConversationStatus.Unavailable:
                    unavailable = true;
                    break;
            }
        }

        if (owners.Count > 1)
        {
            throw new AgentRoutingException(
                StatusCodes.Status409Conflict,
                RouterErrorCodes.ConversationOwnerConflict,
                "Conversation ownership is ambiguous");
        }

        if (unavailable)
        {
            throw new AgentRoutingException(
                StatusCodes.Status503ServiceUnavailable,
                RouterErrorCodes.ConversationOwnerUnresolved,
                "Conversation owner could not be resolved");
        }

        if (owners.Count == 1)
        {
            ConversationProviderAffinity affinity = new(
                owners[0],
                ConversationAffinityState.Confirmed);
            await store.SetAsync(
                tenantId,
                conversationId,
                affinity,
                cancellationToken).ConfigureAwait(false);
            return affinity;
        }

        if (forbidden || requestContext.UserContext.Claims.ContainsKey(AgentClaimTypes.Agent))
        {
            throw ConversationNotFound();
        }

        return null;
    }

    private static async Task<AgentProviderConversationStatus> ResolveProviderAsync(
        IAgentProvider provider,
        AgentProviderRequestContext requestContext,
        string conversationId,
        CancellationToken cancellationToken,
        string? engineId = null)
    {
        try
        {
            if (engineId != null && provider is OpenAgentEngineProvider engine)
                return await engine.ResolveConversationAsync(requestContext, conversationId, engineId, cancellationToken)
                    .ConfigureAwait(false);
            return await provider.ResolveConversationAsync(
                requestContext,
                conversationId,
                cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return AgentProviderConversationStatus.Unavailable;
        }
    }

    private static AgentRoutingException ProviderUnavailable() => new(
        StatusCodes.Status503ServiceUnavailable,
        RouterErrorCodes.AgentProviderUnavailable,
        "Conversation Provider is unavailable");

    private static AgentRoutingException ConversationNotFound() => new(
        StatusCodes.Status404NotFound,
        RouterErrorCodes.ConversationNotFound,
        "Conversation was not found");

    private static string AffinityPartition(AgentProviderRequestContext requestContext)
    {
        var user = requestContext.UserContext;
        var tenant = user.TenantId ?? throw new AgentRoutingException(
            StatusCodes.Status400BadRequest,
            RouterErrorCodes.InvalidTenant,
            "Tenant ID is required");
        return user.Claims.ContainsKey(AgentClaimTypes.Agent) ? user.UserId : tenant;
    }
}
