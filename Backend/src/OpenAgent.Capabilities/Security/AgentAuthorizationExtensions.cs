using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Capabilities.Security;

internal static class AgentAuthorizationExtensions
{
    internal static Task EnsureAgentAuthorizedAsync(this IAgentAuthorizationService authorization,
        string agentId, IAgentUserContext user, CancellationToken ct) =>
        authorization.EnsureAuthorizedAsync(agentId, AgentResourceType.Agent, agentId, "execute", user, ct);

    internal static Task EnsureModelAuthorizedAsync(this IAgentAuthorizationService authorization,
        string agentId, LlmConfig model, IAgentUserContext user, CancellationToken ct) =>
        authorization.EnsureAuthorizedAsync(agentId, AgentResourceType.Model,
            $"{model.Provider}/{model.ModelId}", "invoke", user, ct);

    internal static Task<bool> IsAvailableAsync(this IAgentAuthorizationService authorization,
        string agentId, AgentResourceType resourceType, string resourceId, IAgentUserContext user, CancellationToken ct) =>
        authorization.IsAuthorizedAsync(new(agentId, resourceType, resourceId, "use"), user, ct);

    internal static async Task EnsureAuthorizedAsync(this IAgentAuthorizationService authorization,
        string agentId, AgentResourceType resourceType, string resourceId, string action,
        IAgentUserContext user, CancellationToken ct)
    {
        if (!await authorization.IsAuthorizedAsync(new(agentId, resourceType, resourceId, action), user, ct)
                .ConfigureAwait(false))
            throw new AgentException(AgentErrorCode.PermissionDenied,
                $"Access denied for {resourceType} resource '{resourceId}'");
    }
}
