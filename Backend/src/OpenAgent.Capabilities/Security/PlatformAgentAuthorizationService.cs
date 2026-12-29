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
        if (!_denied.TryGetValue(lookup, out Lazy<Task<IReadOnlyList<string>>>? denied))
        {
            var candidate = new Lazy<Task<IReadOnlyList<string>>>(() => roles.FindDeniedAgentsAsync(
                lookup.TenantId, lookup.PlatformIdentity, [lookup.AgentId], cancellationToken));
            denied = _denied.GetOrAdd(lookup, candidate);
        }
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
        if (userContext.IsApiKey && RolesContainAdmin(userContext.Roles)) return true;

        string resource = ResourceName(request.ResourceType);
        string action = request.Action;
        // ASCII actions fold case one-to-one, so span comparison avoids building the lowered grant strings.
        // Non-ASCII actions can change length under ToLowerInvariant (for example U+0130), so keep the
        // original materialized comparison for them.
        string? loweredAction = IsAscii(action) ? null : action.ToLowerInvariant();
        bool granted = false;
        // Every scope claim is still fully evaluated after a match: a malformed null value throws the same
        // NullReferenceException the previous Split-based implementation raised while building its set.
        if (userContext.Claims is Dictionary<string, string> claims)
        {
            foreach (KeyValuePair<string, string> claim in claims)
            {
                if (IsScopeClaimKey(claim.Key) && ScanClaimValue(claim.Value, resource, action, loweredAction))
                {
                    granted = true;
                }
            }
        }
        else
        {
            foreach (KeyValuePair<string, string> claim in userContext.Claims)
            {
                if (IsScopeClaimKey(claim.Key) && ScanClaimValue(claim.Value, resource, action, loweredAction))
                {
                    granted = true;
                }
            }
        }
        return granted;
    }

    private static bool ScanClaimValue(
        string? value, string resource, string action, string? loweredAction)
    {
        if (value is null)
        {
            throw new NullReferenceException();
        }

        bool granted = false;
        ReadOnlySpan<char> remaining = value.AsSpan();
        while (!remaining.IsEmpty)
        {
            int separator = remaining.IndexOf(' ');
            ReadOnlySpan<char> token = separator < 0 ? remaining : remaining[..separator];
            remaining = separator < 0 ? ReadOnlySpan<char>.Empty : remaining[(separator + 1)..];
            // Matches StringSplitOptions.TrimEntries | RemoveEmptyEntries for the space separator.
            token = token.Trim();
            if (token.IsEmpty)
            {
                continue;
            }

            if (TokenGrants(token, resource, action, loweredAction))
            {
                granted = true;
            }
        }
        return granted;
    }

    private static bool IsScopeClaimKey(string key) =>
        key is "scope" or "scp" or "permissions" or "oa.direct_scope";

    private static bool TokenGrants(
        ReadOnlySpan<char> token, string resource, string action, string? loweredAction)
    {
        if (token.Equals("agent.admin", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (loweredAction is null)
        {
            return TokenEqualsComposite(token, resource, action)
                || TokenEqualsComposite(token, "agent", action);
        }
        return token.Equals($"{resource}.{loweredAction}", StringComparison.OrdinalIgnoreCase)
            || token.Equals($"agent.{loweredAction}", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TokenEqualsComposite(ReadOnlySpan<char> token, string prefix, string suffix)
    {
        int expectedLength = prefix.Length + 1 + suffix.Length;
        if (token.Length != expectedLength)
        {
            return false;
        }
        return token[..prefix.Length].Equals(prefix, StringComparison.OrdinalIgnoreCase)
            && token[prefix.Length] == '.'
            && token[(prefix.Length + 1)..].Equals(suffix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool RolesContainAdmin(IReadOnlyList<string> roles)
    {
        // Matches the ArgumentNullException parameter name produced by Enumerable.Contains on a null source.
        ArgumentNullException.ThrowIfNull(roles, "source");
        for (int index = 0; index < roles.Count; index++)
        {
            if (string.Equals(roles[index], "Admin", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string ResourceName(AgentResourceType resourceType) => resourceType switch
    {
        AgentResourceType.Agent => "agent",
        AgentResourceType.Mcp => "mcp",
        AgentResourceType.Skill => "skill",
        AgentResourceType.Tool => "tool",
        AgentResourceType.Function => "function",
        AgentResourceType.Model => "model",
        _ => resourceType.ToString().ToLowerInvariant()
    };

    private static bool IsAscii(string value)
    {
        foreach (char character in value)
        {
            if (character > 0x7F)
            {
                return false;
            }
        }
        return true;
    }
}
