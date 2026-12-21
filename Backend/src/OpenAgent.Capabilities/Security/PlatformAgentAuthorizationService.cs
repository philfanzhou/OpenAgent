using System.Collections.Concurrent;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Capabilities.Security;

internal sealed class PlatformAgentAuthorizationService(IRoleAccessStore roles) : IAgentAuthorizationService
{
    // Request/execution scoped. Parallel capability checks share the same Agent policy lookup.
    private readonly ConcurrentDictionary<(string Tenant, SsoIdentity? Identity, string Agent), Lazy<Task<IReadOnlyList<string>>>> _denied = new();

    public async Task<bool> IsAuthorizedAsync(
        AgentAuthorizationRequest request,
        IAgentUserContext userContext,
        CancellationToken cancellationToken = default)
    {
        if (!userContext.IsAuthenticated || string.IsNullOrWhiteSpace(userContext.TenantId)
            || string.IsNullOrWhiteSpace(userContext.UserId)) return false;

        if ((userContext.IsApiKey || userContext.IsDelegated || userContext.Claims.ContainsKey("oa.direct_scope"))
            && !HasScopeGrant(request, userContext)) return false;
        if (request.ResourceType == AgentResourceType.Model) return request.Action == "invoke";
        if (string.IsNullOrWhiteSpace(request.AgentId)) return false;

        bool supported = request.ResourceType switch
        {
            AgentResourceType.Agent => request.Action == "execute",
            AgentResourceType.Mcp or AgentResourceType.Skill => request.Action == "use",
            AgentResourceType.Tool or AgentResourceType.Function => request.Action is "use" or "invoke",
            _ => false
        };
        if (!supported) return false;

        cancellationToken.ThrowIfCancellationRequested();
        var lookup = (userContext.TenantId, userContext.PlatformIdentity, request.AgentId);
        var denied = _denied.GetOrAdd(lookup, key =>
            new Lazy<Task<IReadOnlyList<string>>>(() => roles.FindDeniedAgentsAsync(
                key.Tenant, key.Identity, [key.Agent], cancellationToken)));
        try
        {
            return (await denied.Value.ConfigureAwait(false)).Count == 0;
        }
        catch
        {
            // A concurrent caller may already have replaced this failed lookup.
            _denied.TryRemove(new(lookup, denied));
            throw;
        }
    }

    private static bool HasScopeGrant(AgentAuthorizationRequest request, IAgentUserContext userContext)
    {
        // 单租户的 DirectScopes 来自服务端配置，SSO 角色不替代该限制。
        if (userContext.IsApiKey && userContext.Roles.Contains("Admin", StringComparer.OrdinalIgnoreCase)) return true;

        string resource = request.ResourceType.ToString().ToLowerInvariant();
        string action = request.Action.ToLowerInvariant();
        HashSet<string> scopes = userContext.Claims
            .Where(item => item.Key is "scope" or "scp" or "permissions" or "oa.direct_scope")
            .SelectMany(item => item.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return scopes.Contains("agent.admin")
            || scopes.Contains($"{resource}.{action}") || scopes.Contains($"agent.{action}");
    }
}
