using Microsoft.Extensions.Logging;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Capabilities.Security;
using OpenAgent.Application.Tooling.Abstractions;

namespace OpenAgent.Application.Capabilities.Mcp;

/// <summary>
/// 按 Agent 配置解析启用中的外部 MCP server 定义，交由运行时驱动经 ACP
/// session/new 透传给 harness 原生连接。平台不再代理连接外部 server：
/// 逐调用的工具授权/预算只在平台自有工具上生效，透传 server 的凭据与
/// 限流由 harness 直接持有（见 docs/integrations/opencode-runtime.md）。
/// 租户注册表（IMcpConfigRepository）是唯一定义来源；内联 Servers 仅为
/// 存量 Agent 配置保留。
/// 被跳过的 server 不影响其余 server 透传，但会记一条带原因的告警：
/// 否则绑定已保存而模型看不到工具，服务端没有任何可定位的线索。
/// </summary>
internal sealed class McpFeatureFactory(
    AgentAuthorizationGate authorization,
    IMcpConfigRepository? repository = null,
    ILogger<McpFeatureFactory>? logger = null) : IAgentFeatureFactory
{
    public async Task<AgentFeature> CreateAsync(
        string agentId,
        AgentConfig config,
        IAgentUserContext user,
        CancellationToken cancellationToken)
    {
        List<RuntimeMcpServer> servers = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        IEnumerable<McpServerConfig> configured;
        if (repository is not null && !string.IsNullOrWhiteSpace(user.TenantId) && config.Mcp.EnabledServerIds.Count > 0)
        {
            List<McpServerConfig> persisted = [];
            foreach (string id in config.Mcp.EnabledServerIds)
            {
                McpServerConfig? saved = await repository.GetAsync(user.TenantId, id, cancellationToken).ConfigureAwait(false);
                if (saved is not null)
                {
                    persisted.Add(saved);
                }
                else
                {
                    Skipped(agentId, user.TenantId, id, "NotFound");
                }
            }
            configured = persisted;
        }
        else
        {
            // 无租户上下文或无仓储时无法解析 EnabledServerIds，退化为内联存量配置。
            configured = config.Mcp.Servers;
        }
        // 空 TenantId 的存量 profile 视为全局可用，与 AgentAuthorizationGate 对 LLM profile 的约定一致。
        foreach (McpServerConfig server in configured)
        {
            string name = string.IsNullOrWhiteSpace(server.Name) ? server.Url : server.Name;
            if (!string.IsNullOrEmpty(server.TenantId)
                && !string.Equals(server.TenantId, user.TenantId, StringComparison.Ordinal))
            {
                Skipped(agentId, user.TenantId, name, "TenantMismatch");
                continue;
            }
            if (!seen.Add(name))
            {
                continue;
            }
            if (!await authorization.IsAvailableAsync(
                    agentId,
                    AgentResourceType.Mcp,
                    name,
                    user,
                    cancellationToken).ConfigureAwait(false))
            {
                Skipped(agentId, user.TenantId, name, "Unauthorized");
                continue;
            }
            servers.Add(new RuntimeMcpServer(
                name,
                server.Url,
                server.Type == McpServerType.SSE ? "sse" : "http"));
        }
        return new AgentFeature { McpServers = servers };
    }

    private void Skipped(string agentId, string? tenantId, string server, string reason)
    {
        if (logger is not null)
        {
            McpLog.ServerSkipped(logger, agentId, tenantId, server, reason);
        }
    }
}

/// <summary>MCP 透传域源生成日志。</summary>
internal static partial class McpLog
{
    [LoggerMessage(EventId = 2311, Level = LogLevel.Warning,
        Message = "External MCP server was skipped for this turn. AgentId={AgentId}, TenantId={TenantId}, Server={Server}, Reason={Reason}")]
    internal static partial void ServerSkipped(ILogger logger, string agentId, string? tenantId, string server, string reason);
}
