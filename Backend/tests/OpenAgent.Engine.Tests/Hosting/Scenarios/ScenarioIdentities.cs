using System.Collections.Concurrent;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>
/// 真实 ApiKeyAuthenticationHandler 使用的身份解析器（进程内）：场景按 API Key 登记、撤销或
/// 改写身份，用于验证 Claims 授权与权限变化；认证本身仍走平台真实处理链。
/// </summary>
internal sealed class ScenarioIdentities : IThirdPartyApiKeyIdentityResolver
{
    private readonly ConcurrentDictionary<string, ScenarioIdentity> _identities = new(StringComparer.Ordinal);

    internal IReadOnlyCollection<ScenarioIdentity> All => _identities.Values.ToArray();

    internal ScenarioIdentity Register(ScenarioIdentity identity)
    {
        _identities[identity.ApiKey] = identity;
        return identity;
    }

    /// <summary>撤销 Key：之后的请求在认证阶段被拒绝。</summary>
    internal bool Revoke(string apiKey) => _identities.TryRemove(apiKey, out _);

    /// <summary>用同一 Key 替换身份（例如收回 scope、调整角色）：下一次请求立即生效。</summary>
    internal ScenarioIdentity Replace(ScenarioIdentity identity)
    {
        if (!_identities.ContainsKey(identity.ApiKey))
        {
            throw new InvalidOperationException($"Identity '{identity.Name}' is not registered.");
        }
        _identities[identity.ApiKey] = identity;
        return identity;
    }

    public Task<ThirdPartyApiKeyIdentity?> ResolveAsync(string apiKey, CancellationToken cancellationToken = default) =>
        Task.FromResult(_identities.TryGetValue(apiKey, out ScenarioIdentity? identity)
            ? identity.ToApiKeyIdentity()
            : null);

    /// <summary>tenant-a 的普通成员，具备完整 scope。</summary>
    internal ScenarioIdentity Member(string tenantId = "tenant-a", string userId = "alice") => Register(new ScenarioIdentity
    {
        Name = userId, TenantId = tenantId, UserId = userId, ApiKey = "key-" + userId + "-" + tenantId, Scopes = ScenarioIdentity.FullScopes
    });
}
