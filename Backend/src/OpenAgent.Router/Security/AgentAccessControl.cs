using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Router.Security;

internal sealed class AgentAccessControl(
    IAgentVisibilityService visibilityService) : IAgentAccessControl
{
    private const int LookupBatchSize = 64;

    public async Task<IReadOnlyList<AgentSummary>> GetAuthorizedAgentsAsync(
        IAgentUserContext userContext,
        IReadOnlyList<AgentSummary> agents,
        CancellationToken cancellationToken)
    {
        HashSet<string> visible = new(StringComparer.Ordinal);
        foreach (string[] ids in agents.Select(agent => agent.AgentId).Distinct(StringComparer.Ordinal).Chunk(LookupBatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Let the shared multiplexer pipeline independent GETs. A multi-key MGET
            // would turn a wrong-type ACL into a missing (unrestricted) entry.
            bool[] allowed = await Task.WhenAll(ids.Select(id =>
                visibilityService.IsAgentVisibleToUserAsync(id, userContext, cancellationToken))).ConfigureAwait(false);
            for (int i = 0; i < ids.Length; i++)
            {
                if (allowed[i]) visible.Add(ids[i]);
            }
        }

        // Deduplicate only the lookups. The catalog must still detect duplicate IDs.
        return agents.Where(agent => visible.Contains(agent.AgentId)).ToArray();
    }
}
