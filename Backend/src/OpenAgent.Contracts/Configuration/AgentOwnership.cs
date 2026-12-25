namespace OpenAgent.Contracts.Configuration;

/// <summary>归属为空时通用。旧目录数据先按整个租户的绑定解析，避免遗漏其他 Agent 的专属资源。</summary>
public static class AgentOwnership
{
    // MCP 只能由一个 Agent 独占。存量多归属在管理员完成修正前不下发。
    public static bool IsAvailable(McpServerConfig server, string agentId, bool legacyBound) =>
        server.AgentIds is not { Count: > 1 }
        && IsAvailable(server.AgentIds, server.IsClassified, agentId, legacyBound);

    public static bool AllowsMcp(IReadOnlyCollection<string> owners, string agentId) =>
        owners.Count <= 1 && Allows(owners, agentId);

    public static bool IsAvailable(SkillInstanceConfig skill, string agentId, bool legacyBound) =>
        IsAvailable(skill.AgentIds, skill.IsClassified, agentId, legacyBound);

    public static bool IsAvailable(
        IReadOnlyList<string>? agentIds,
        bool? isClassified,
        string agentId,
        bool legacyBound)
    {
        if (agentIds != null)
        {
            return IsGeneric(agentIds) || Owns(agentIds, agentId);
        }
        return isClassified == true || legacyBound;
    }

    public static bool Allows(IReadOnlyCollection<string> owners, string agentId) =>
        owners.Count == 0 || owners.Contains(agentId, StringComparer.Ordinal);

    public static bool Owns(IReadOnlyList<string>? agentIds, string agentId) =>
        agentIds != null && agentIds.Contains(agentId, StringComparer.Ordinal);

    public static bool IsGeneric(IReadOnlyList<string>? agentIds) => agentIds is { Count: 0 };
}
