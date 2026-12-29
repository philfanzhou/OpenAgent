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
        if (servers is not { Count: > 0 })
        {
            return [];
        }
        List<McpServer> mapped = new(servers.Count);
        foreach (RuntimeMcpServer server in servers)
        {
            string name = McpServerName.RuntimeName(server.Name);
            if (McpServerName.IsReserved(name) || server.DisabledTools is { Count: > 0 })
            {
                continue;
            }
            mapped.Add(Create(server, name));
        }
        return mapped.ToArray();
    }

    // OpenCode registers servers by name before discovering tools. Pi already allocates unique namespaces.
    internal static McpServer[] MapForOpenCode(IReadOnlyList<RuntimeMcpServer>? servers)
    {
        if (servers is not { Count: > 0 })
        {
            return [];
        }
        List<(RuntimeMcpServer Server, string Name)> candidates = new(servers.Count);
        foreach (RuntimeMcpServer server in servers)
        {
            string name = McpServerName.RuntimeName(server.Name);
            if (!McpServerName.IsReserved(name))
            {
                candidates.Add((server, name));
            }
        }
        if (candidates.Count == 0)
        {
            return [];
        }

        (RuntimeMcpServer Server, string Name)[] entries = candidates.ToArray();
        HashSet<string> names = new(entries.Length, StringComparer.Ordinal);
        Dictionary<string, List<int>> groups = new(StringComparer.Ordinal);
        List<string> groupOrder = [];
        for (int index = 0; index < entries.Length; index++)
        {
            string name = entries[index].Name;
            names.Add(name);
            if (!groups.TryGetValue(name, out List<int>? members))
            {
                members = [];
                groups.Add(name, members);
                groupOrder.Add(name);
            }
            members.Add(index);
        }

        foreach (string key in groupOrder)
        {
            List<int> members = groups[key];
            if (members.Count <= 1)
            {
                continue;
            }
            // Keep the original spelling if it already matches the namespace, regardless of binding order.
            for (int position = 1; position < members.Count; position++)
            {
                int current = members[position];
                int scan = position - 1;
                while (scan >= 0 && CompareGroupMember(entries, members[scan], current, key) > 0)
                {
                    members[scan + 1] = members[scan];
                    scan--;
                }
                members[scan + 1] = current;
            }
            int suffix = 2;
            for (int position = 1; position < members.Count; position++)
            {
                int index = members[position];
                string alias;
                do
                {
                    alias = FormattableString.Invariant($"{key}-{suffix++}");
                }
                while (!names.Add(alias));
                entries[index].Name = alias;
            }
        }

        McpServer[] mapped = new McpServer[entries.Length];
        for (int index = 0; index < entries.Length; index++)
        {
            mapped[index] = Create(entries[index].Server, entries[index].Name);
        }
        return mapped;
    }

    private static int CompareGroupMember(
        (RuntimeMcpServer Server, string Name)[] entries,
        int left,
        int right,
        string groupKey)
    {
        int byOriginal = (entries[left].Server.Name != groupKey).CompareTo(entries[right].Server.Name != groupKey);
        return byOriginal != 0
            ? byOriginal
            : StringComparer.Ordinal.Compare(entries[left].Server.Name, entries[right].Server.Name);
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
