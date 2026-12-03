using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Runtime.Acp.Protocol;

namespace OpenAgent.Runtime;

/// <summary>把平台解析出的外部 MCP server 定义映射为 ACP session/new 条目；对任何 ACP harness 通用。</summary>
internal static class AcpSessionMcp
{
    /// <summary>名称按 harness 拼工具名的规则归一；保留名会顶掉平台工具桥，不透传。</summary>
    internal static McpServer[] Map(IReadOnlyList<RuntimeMcpServer>? servers)
    {
        if (servers is null || servers.Count == 0)
        {
            return [];
        }
        return servers
            .Select(server => new McpServer(McpServerName.RuntimeName(server.Name))
            {
                Type = server.Type,
                Url = server.Url,
                Headers = []
            })
            .Where(server => !McpServerName.IsReserved(server.Name))
            .ToArray();
    }

    /// <summary>与 <see cref="Map"/> 送出的条目相同的 harness 侧名称，供驱动生成工具权限。</summary>
    internal static IEnumerable<string> Names(IReadOnlyList<RuntimeMcpServer>? servers) =>
        Map(servers).Select(server => server.Name);
}
