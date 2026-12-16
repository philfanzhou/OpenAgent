using OpenAgent.Capabilities.Security;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Application.Capabilities.Mcp;

public interface IMcpTrialAuthorization
{
    Task<bool> CanInvokeAsync(IAgentUserContext user, string agentId, string server, string tool, CancellationToken ct);
}

internal sealed class McpTrialAuthorization(IAgentAuthorizationService authorization) : IMcpTrialAuthorization
{
    public async Task<bool> CanInvokeAsync(IAgentUserContext user, string agentId, string server, string tool, CancellationToken ct)
    {
        foreach (var request in new AgentAuthorizationRequest[]
        {
            new(agentId, AgentResourceType.Agent, agentId, "execute"),
            new(agentId, AgentResourceType.Mcp, server, "use"),
            new(agentId, AgentResourceType.Tool, tool, "invoke")
        })
        {
            if (!await authorization.IsAuthorizedAsync(request, user, ct).ConfigureAwait(false)) return false;
        }
        return true;
    }
}
