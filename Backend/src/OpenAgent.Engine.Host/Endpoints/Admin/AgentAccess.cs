using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Config;
using OpenAgent.Engine.Host.Middleware;

namespace OpenAgent.Engine.Host.Endpoints.Admin;

/// <summary>
/// 管理端按 Agent 访问范围过滤时使用的范围计算，与聊天目录和新轮次共用
/// IRoleAccessStore 的判定：受限 Agent 对缺少对应角色的 SSO 用户，以及 Basic、API Key
/// 等非 SSO 身份一律视为无权限。
/// </summary>
internal static class AgentAccess
{
    /// <summary>当前请求的用户在租户内可见的 Agent 范围。</summary>
    internal static async Task<AccessScope> ScopeAsync(
        HttpContext context,
        ResourceOwnership ownership,
        IRoleAccessStore roles,
        CancellationToken cancellationToken)
    {
        string tenantId = AgentEndpointRequestMapper.RequireTenant(context);
        IReadOnlyList<string> known = await ownership.ListAgentIdsAsync(tenantId, cancellationToken)
            .ConfigureAwait(false);
        return await ScopeAsync(
            roles, known, tenantId, context.GetAgentRequest().User.SsoIdentity, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<AccessScope> ScopeAsync(
        IRoleAccessStore roles,
        IReadOnlyList<string> known,
        string tenantId,
        SsoIdentity? identity,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> denied = known.Count == 0
            ? []
            : await roles.FindDeniedAgentsAsync(tenantId, identity, [.. known], cancellationToken).ConfigureAwait(false);
        HashSet<string> accessible = known
            .Where(agentId => !denied.Contains(agentId, StringComparer.Ordinal))
            .ToHashSet(StringComparer.Ordinal);
        return new AccessScope(known.ToHashSet(StringComparer.Ordinal), accessible);
    }
}
