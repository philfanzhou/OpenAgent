using OpenAgent.Contracts.Capabilities;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Capabilities.Security;
using OpenAgent.Application.Tooling.Abstractions;

namespace OpenAgent.Application.Capabilities.Mcp;

/// <summary>
/// 按 Agent 归属解析可用的外部 MCP server 定义，交由运行时驱动经 ACP
/// session/new 透传给 harness 原生连接。平台不再代理连接外部 server：
/// 逐调用的工具授权/预算只在平台自有工具上生效，透传 server 的凭据与
/// 限流由 harness 直接持有（见 docs/integrations/opencode-runtime.md）。
/// 租户注册表优先，内联 Servers 仅为存量配置保留。按可用范围和历史归属过滤后，
/// 与 Agent 选用清单取交集。缺少清单的旧配置沿用自动加载规则。
/// </summary>
internal sealed class McpFeatureFactory(
    IAgentAuthorizationService authorization,
    IMcpConfigRepository? repository = null,
    IAgentConfigRepository? agents = null,
    IAgentSecretResolver? secrets = null) : IAgentFeatureFactory
{
    public async Task<AgentFeature> CreateAsync(
        string agentId,
        AgentConfig config,
        IAgentUserContext user,
        CancellationToken cancellationToken)
    {
        var selected = config.Mcp.SelectedServerIds?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (selected is { Count: 0 }) return new AgentFeature();

        List<McpServerConfig> configured = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        bool useRepository = repository is not null && !string.IsNullOrWhiteSpace(user.TenantId);
        if (useRepository)
        {
            IReadOnlyList<McpServerConfig> persisted = await repository!
                .ListAsync(user.TenantId!, cancellationToken).ConfigureAwait(false);
            LegacyBindings? legacy = config.TenantId == user.TenantId ? config.TurnBindings : null;
            if (legacy == null && agents != null && persisted.Any(s => s.AgentIds == null && s.IsClassified != true))
                legacy = await LegacyBindings.LoadAsync(agents, user.TenantId!, cancellationToken).ConfigureAwait(false);
            AddAvailable(configured, seen, user.TenantId, persisted, server =>
                AgentOwnership.IsAvailable(
                    server,
                    agentId,
                    legacy != null ? AgentOwnership.Allows(legacy.McpOwners(server.Name), agentId)
                        : config.Mcp.EnabledServerIds.Contains(server.Name, StringComparer.OrdinalIgnoreCase)));
            // 先在可用目录项中去重，再阻止同名内联副本补回不可见的服务。
            if (config.Mcp.Servers.Count != 0)
                seen.UnionWith(persisted.Select(Name));
        }
        // 显式选用时允许独立的旧内联服务。未设置选用名单时仍按原规则优先使用旧绑定。
        if (selected != null || !useRepository || config.Mcp.EnabledServerIds.Count == 0)
        {
            AddAvailable(configured, seen, user.TenantId, config.Mcp.Servers,
                server => AgentOwnership.IsAvailable(server, agentId, legacyBound: true));
        }

        List<RuntimeMcpServer> servers = [];
        foreach (McpServerConfig server in configured)
        {
            if (selected != null && !selected.Contains(Name(server))) continue;
            if (!await authorization.IsAvailableAsync(
                    agentId,
                    AgentResourceType.Mcp,
                    Name(server),
                    user,
                    cancellationToken).ConfigureAwait(false))
            {
                continue;
            }
            servers.Add(new RuntimeMcpServer(
                Name(server),
                server.Url,
                server.Type == McpServerType.SSE ? "sse" : "http",
                server.DisabledTools)
            {
                Credential = await server.ResolveCredentialAsync(secrets, user.TenantId!, cancellationToken).ConfigureAwait(false)
            });
        }
        return new AgentFeature { McpServers = servers };
    }

    private static void AddAvailable(
        List<McpServerConfig> target,
        HashSet<string> seen,
        string? tenantId,
        IEnumerable<McpServerConfig> candidates,
        Func<McpServerConfig, bool> available)
    {
        foreach (McpServerConfig server in candidates)
        {
            // 空 TenantId 的存量 profile 视为全局可用。
            if (!string.IsNullOrEmpty(server.TenantId)
                && !string.Equals(server.TenantId, tenantId, StringComparison.Ordinal))
            {
                continue;
            }
            if (available(server) && seen.Add(Name(server)))
            {
                target.Add(server);
            }
        }
    }

    private static string Name(McpServerConfig server) =>
        string.IsNullOrWhiteSpace(server.Name) ? server.Url : server.Name;
}
