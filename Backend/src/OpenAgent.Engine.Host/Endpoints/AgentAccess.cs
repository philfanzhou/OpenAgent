using Microsoft.AspNetCore.Http.HttpResults;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Config;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Hosting.Errors;

namespace OpenAgent.Engine.Host.Endpoints;

/// <summary>
/// 聊天目录与管理端共享 Agent 范围计算，新轮次使用相同的
/// IRoleAccessStore 的判定。受限 Agent 仅允许具有名单内平台角色的身份。
/// </summary>
internal static class AgentAccess
{
    internal static ProblemHttpResult Forbidden(HttpContext context) =>
        TypedResults.Problem(AgentProblemDetails.PermissionDenied("当前用户无权操作此资源。", context));

    internal static async Task<IReadOnlyList<AgentSummary>> FilterAsync(
        HttpContext context, IRoleAccessStore roles, IReadOnlyList<AgentSummary> agents, CancellationToken ct)
    {
        if (agents.Count == 0) return [];
        var denied = await roles.FindDeniedAgentsAsync(AgentEndpointRequestMapper.RequireTenant(context),
            context.GetAgentRequest().User.PlatformIdentity, agents.Select(a => a.AgentId).ToArray(), ct)
            .ConfigureAwait(false);
        if (denied.Count == 0) return agents;
        var excluded = denied.ToHashSet(StringComparer.Ordinal);
        return agents.Where(a => !excluded.Contains(a.AgentId)).ToArray();
    }

    // 资源管理页按用户可管理范围列出目录，Agent 选用窗口进一步限制到当前 Agent。
    internal static bool TrySelectAgent(HttpContext context, AccessScope scope, out AccessScope selected)
    {
        selected = scope;
        if (!context.Request.Query.TryGetValue("agentId", out var values)) return true;
        if (values.Count != 1 || values[0] is not { } id || !scope.Accessible.Contains(id)) return false;
        selected = scope with { Accessible = new HashSet<string>(StringComparer.Ordinal) { id } };
        return true;
    }

    /// <summary>当前请求的用户在租户内可见的 Agent 范围。</summary>
    internal static async Task<AccessScope> ScopeAsync(
        HttpContext context,
        ResourceOwnership ownership,
        IRoleAccessStore roles,
        CancellationToken cancellationToken)
    {
        if (context.Features.Get<AccessScope>() is { } cached) return cached;
        string tenantId = AgentEndpointRequestMapper.RequireTenant(context);
        IReadOnlyList<string> known = await ownership.ListAgentIdsAsync(tenantId, cancellationToken)
            .ConfigureAwait(false);
        AccessScope scope = await ScopeAsync(
            roles, known, tenantId, context.GetAgentRequest().User.PlatformIdentity, cancellationToken).ConfigureAwait(false);
        context.Features.Set(scope);
        return scope;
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
        HashSet<string> accessible = known.ToHashSet(StringComparer.Ordinal);
        accessible.ExceptWith(denied);
        return new AccessScope(known.ToHashSet(StringComparer.Ordinal), accessible);
    }
}
