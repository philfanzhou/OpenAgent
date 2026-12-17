namespace OpenAgent.Contracts.Configuration;

/// <summary>
/// MCP server 与 Skill 目录项相对 Agent 的归属规则。三种状态：
/// <list type="bullet">
/// <item><c>AgentIds</c> 为空列表：通用，对租户内所有 Agent 可用；</item>
/// <item><c>AgentIds</c> 非空：专属，只对列出的 Agent 可用；</item>
/// <item><c>AgentIds</c> 为 null：未归类。其中 <c>IsClassified</c> 为 true 的是被明确解除了归属，
/// 不对任何 Agent 生效；其余是归属功能之前保存、尚未被归类的条目，只有仍留在 Agent 旧绑定列表
/// （McpConfig.EnabledServerIds / SkillsConfig.EnabledSkills）里才可用，升级前的行为因此不变。</item>
/// </list>
/// </summary>
public static class AgentOwnership
{
    public static bool IsAvailable(McpServerConfig server, string agentId, bool legacyBound) =>
        IsAvailable(server.AgentIds, server.IsClassified, agentId, legacyBound);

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
        return isClassified == true ? false : legacyBound;
    }

    public static bool Owns(IReadOnlyList<string>? agentIds, string agentId) =>
        agentIds != null && agentIds.Contains(agentId, StringComparer.Ordinal);

    public static bool IsGeneric(IReadOnlyList<string>? agentIds) => agentIds is { Count: 0 };
}
