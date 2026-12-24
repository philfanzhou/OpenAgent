using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Runtime.Acp.Protocol;

namespace OpenAgent.Runtime;

/// <summary>把平台解析出的外部 MCP server 定义映射为 ACP session/new 条目；对任何 ACP harness 通用。</summary>
internal static class AcpSessionMcp
{
    /// <summary>名称按 harness 拼工具名的规则归一；保留名会顶掉平台工具桥，不透传。</summary>
    internal static McpServer[] Map(IReadOnlyList<RuntimeMcpServer>? servers) =>
        Candidates(servers).Where(entry => entry.Server.DisabledTools is not { Count: > 0 }).Select(entry => Create(entry.Server, entry.Name)).ToArray();

    // OpenCode registers servers by name before discovering tools. Pi already allocates unique namespaces.
    internal static McpServer[] MapForOpenCode(IReadOnlyList<RuntimeMcpServer>? servers)
    {
        var entries = Candidates(servers).ToArray();
        HashSet<string> names = entries.Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var group in Enumerable.Range(0, entries.Length).GroupBy(index => entries[index].Name, StringComparer.Ordinal))
        {
            // Keep the original spelling if it already matches the namespace, regardless of binding order.
            int suffix = 2;
            foreach (int index in group
                .OrderBy(index => entries[index].Server.Name != group.Key)
                .ThenBy(index => entries[index].Server.Name, StringComparer.Ordinal)
                .Skip(1))
            {
                string alias;
                do
                {
                    alias = FormattableString.Invariant($"{group.Key}-{suffix++}");
                }
                while (!names.Add(alias));
                entries[index].Name = alias;
            }
        }

        return entries.Select(entry => Create(entry.Server, entry.Name)).ToArray();
    }

    internal static IEnumerable<(string Server, string Tool)> OpenCodeDenials(IReadOnlyList<RuntimeMcpServer>? servers)
    {
        foreach (var (candidate, alias) in Candidates(servers).Zip(MapForOpenCode(servers)))
            foreach (string tool in candidate.Server.DisabledTools ?? [])
                yield return (alias.Name, McpServerName.RuntimeName(tool));
    }

    private static IEnumerable<(RuntimeMcpServer Server, string Name)> Candidates(IReadOnlyList<RuntimeMcpServer>? servers) =>
        (servers ?? [])
            .Select(server => (Server: server, Name: McpServerName.RuntimeName(server.Name)))
            .Where(entry => !McpServerName.IsReserved(entry.Name));

    private static McpServer Create(RuntimeMcpServer server, string name) => new(name)
    {
        Type = server.Type,
        Url = server.Url,
        Headers = server.Credential is { } auth ? [new(auth.Header, auth.Value)] : []
    };
}
