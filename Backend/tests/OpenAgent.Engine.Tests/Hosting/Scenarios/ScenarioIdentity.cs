using OpenAgent.Contracts.Security;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>
/// 场景测试使用的调用方身份：经真实 Bearer API Key 认证进入 ClaimsPrincipal，
/// 再由真实 AgentUserContextMiddleware 还原为 IAgentUserContext（Roles / Claims 均为真实声明）。
/// </summary>
internal sealed record ScenarioIdentity
{
    internal required string Name { get; init; }
    internal required string TenantId { get; init; }
    internal required string UserId { get; init; }
    internal required string ApiKey { get; init; }
    internal IReadOnlyList<string> Roles { get; init; } = [];
    /// <summary>承载 scope 的声明类型：scope / scp / permissions 均为受支持的写法。</summary>
    internal string ScopeClaimType { get; init; } = "scope";
    internal string Scopes { get; init; } = string.Empty;
    internal IReadOnlyDictionary<string, string> ExtraClaims { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>允许执行 Agent、调用模型、发现/调用工具并使用外部 MCP 与 Skill 的最小 scope 集合。</summary>
    internal const string FullScopes =
        "agent.execute model.invoke tool.use function.use tool.invoke function.invoke mcp.use skill.use";

    internal ThirdPartyApiKeyIdentity ToApiKeyIdentity() => new()
    {
        UserId = UserId,
        Username = Name,
        TenantId = TenantId,
        Roles = Roles,
        Claims = BuildClaims()
    };

    private IReadOnlyDictionary<string, string> BuildClaims()
    {
        Dictionary<string, string> claims = new(ExtraClaims, StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(Scopes))
        {
            claims[ScopeClaimType] = Scopes;
        }
        return claims;
    }
}
