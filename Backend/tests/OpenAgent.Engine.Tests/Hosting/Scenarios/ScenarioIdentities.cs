using System.Collections.Concurrent;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Engine.Tests.Hosting;

internal sealed record ScenarioIdentity(
    string UserId, string TenantId, string Scopes, string ScopeClaimType, IReadOnlyList<string> Roles)
{
    internal const string FullScopes =
        "agent.execute model.invoke tool.use function.use tool.invoke function.invoke mcp.use skill.use";

    internal string ApiKey => $"key-{UserId}-{TenantId}";

    internal ThirdPartyApiKeyIdentity ToApiKeyIdentity() => new()
    {
        UserId = UserId,
        Username = UserId,
        TenantId = TenantId,
        Roles = Roles,
        Claims = string.IsNullOrWhiteSpace(Scopes)
            ? new Dictionary<string, string>()
            : new Dictionary<string, string> { [ScopeClaimType] = Scopes }
    };
}

/// <summary>
/// 真实 ApiKeyAuthenticationHandler 使用的身份解析器（进程内）：场景按 API Key 登记、撤销或
/// 改写身份，用于验证 Claims 授权与权限变化；认证本身仍走平台真实处理链。
/// </summary>
internal sealed class ScenarioIdentities : IThirdPartyApiKeyIdentityResolver
{
    private readonly ConcurrentDictionary<string, ScenarioIdentity> _identities = new(StringComparer.Ordinal);

    internal ScenarioIdentity Register(ScenarioIdentity identity)
    {
        _identities[identity.ApiKey] = identity;
        return identity;
    }

    /// <summary>撤销 Key：之后的请求在认证阶段被拒绝。</summary>
    internal bool Revoke(string apiKey) => _identities.TryRemove(apiKey, out _);

    public Task<ThirdPartyApiKeyIdentity?> ResolveAsync(string apiKey, CancellationToken cancellationToken = default) =>
        Task.FromResult(_identities.TryGetValue(apiKey, out ScenarioIdentity? identity)
            ? identity.ToApiKeyIdentity()
            : null);
}
