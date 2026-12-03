using Microsoft.Extensions.Logging;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Runtime.Acp.Protocol;

namespace OpenAgent.Runtime;

/// <summary>
/// 把平台解析出的外部 MCP server 定义映射为 ACP session/new 条目；对任何 ACP harness 通用。
/// harness 用服务器名拼工具名，所以送出的名称、OpenCode 的权限通配与归一后的名称必须是同一个值。
/// </summary>
internal static partial class AcpSessionMcp
{
    /// <summary>归一、去重并剔除保留名后的条目；被舍弃的 server 记一条告警。</summary>
    internal static McpServer[] Map(IReadOnlyList<RuntimeMcpServer>? servers, ILogger logger, string traceId)
    {
        List<Dropped> dropped = [];
        List<McpServer> mapped = [];
        foreach ((RuntimeMcpServer server, string name) in Select(servers, dropped))
        {
            mapped.Add(new McpServer(name)
            {
                Type = server.Type,
                Url = server.Url,
                Headers = []
            });
        }
        foreach (Dropped drop in dropped)
        {
            PassthroughDropped(logger, traceId, drop.Server, drop.Name, drop.Reason);
        }
        return [.. mapped];
    }

    /// <summary>与 <see cref="Map"/> 同一套筛选得到的 harness 侧名称，供驱动生成工具权限。</summary>
    internal static IReadOnlyList<string> Names(IReadOnlyList<RuntimeMcpServer>? servers) =>
        [.. Select(servers, null).Select(entry => entry.Name)];

    private static List<(RuntimeMcpServer Server, string Name)> Select(
        IReadOnlyList<RuntimeMcpServer>? servers, List<Dropped>? dropped)
    {
        List<(RuntimeMcpServer Server, string Name)> selected = [];
        if (servers is null)
        {
            return selected;
        }
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (RuntimeMcpServer server in servers)
        {
            string name = McpServerName.RuntimeName(server.Name);
            // 保留名会顶掉平台工具桥或被事件映射误认为平台工具；归一后重名时各 harness 行为不一致，
            // 统一只保留首次出现的一个。
            if (McpServerName.IsReserved(name))
            {
                dropped?.Add(new Dropped(server.Name, name, "ReservedName"));
            }
            else if (seen.Add(name))
            {
                selected.Add((server, name));
            }
            else
            {
                dropped?.Add(new Dropped(server.Name, name, "DuplicateName"));
            }
        }
        return selected;
    }

    private readonly record struct Dropped(string Server, string Name, string Reason);

    [LoggerMessage(EventId = 4508, Level = LogLevel.Warning,
        Message = "External MCP server was not passed to the harness. TraceId={TraceId}, Server={Server}, RuntimeName={RuntimeName}, Reason={Reason}")]
    private static partial void PassthroughDropped(ILogger logger, string traceId, string server, string runtimeName, string reason);
}
