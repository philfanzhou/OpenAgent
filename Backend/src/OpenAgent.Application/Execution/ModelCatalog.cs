using OpenAgent.Capabilities.Security;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Application.Execution;

internal sealed class ModelCatalog(IAgentAuthorizationService authorization, ILlmConfigRepository? profiles = null) : IModelCatalog
{
    public async Task<IReadOnlyList<ModelChoice>> ListAsync(
        string tenantId, IAgentUserContext user, CancellationToken cancellationToken)
    {
        if (profiles == null || !user.IsAuthenticated || user.TenantId != tenantId) return [];
        List<ModelChoice> result = [];
        // No key resolution. Agent-specific authorization is checked again on invocation.
        foreach (var profile in await profiles.ListAsync(tenantId, cancellationToken).ConfigureAwait(false))
        {
            if (profile.TenantId != tenantId || profile.Format.IsImageGeneration()
                || !await authorization.IsAuthorizedAsync(
                new(string.Empty, AgentResourceType.Model, $"{profile.Id}/{profile.ModelId}", "invoke"), user,
                cancellationToken).ConfigureAwait(false)) continue;
            result.Add(new(profile.Id, profile.Name, profile.ModelId, profile.ContextTokens));
        }
        return result;
    }
}
