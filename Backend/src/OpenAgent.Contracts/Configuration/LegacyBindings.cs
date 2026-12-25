using OpenAgent.Contracts.Models;

namespace OpenAgent.Contracts.Configuration;

/// <summary>
/// 旧绑定列表（McpConfig.EnabledServerIds / SkillsConfig.EnabledSkills）派生出的归属：
/// 尚未归类的目录项仍靠这些绑定生效，管理端展示与写入前都要先把它们换算成归属。
/// </summary>
public sealed class LegacyBindings
{
    public static async Task<LegacyBindings> LoadAsync(IAgentConfigRepository agents, string tenantId, CancellationToken cancellationToken)
    {
        return FromAgents(await agents.ListAsync(tenantId, cancellationToken).ConfigureAwait(false));
    }

    public static LegacyBindings FromAgents(IEnumerable<AgentConfigEntity> sources)
    {
        LegacyBindings bindings = new();
        foreach (AgentConfigEntity entity in sources)
        {
            if (string.IsNullOrWhiteSpace(entity.AgentId))
            {
                continue;
            }
            foreach (string serverId in entity.Config.Mcp?.EnabledServerIds ?? [])
                bindings.BindMcp(entity.AgentId, serverId);
            foreach (string skillId in entity.Config.Skills?.EnabledSkills ?? [])
                bindings.BindSkill(entity.AgentId, skillId);
        }
        return bindings;
    }

    private readonly Dictionary<string, HashSet<string>> _mcp = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _skills = new(StringComparer.OrdinalIgnoreCase);

    private void BindMcp(string agentId, string serverId)
    {
        if (!string.IsNullOrWhiteSpace(serverId))
        {
            Bind(_mcp, agentId, serverId);
        }
    }

    private void BindSkill(string agentId, string skillId)
    {
        if (!string.IsNullOrWhiteSpace(skillId))
        {
            Bind(_skills, agentId, skillId);
        }
    }

    public IReadOnlyCollection<string> McpOwners(string serverId) =>
        _mcp.GetValueOrDefault(serverId) ?? [];

    // 旧绑定可以写 Skill 的 Id 或名称，两处都要查。
    public IReadOnlyCollection<string> SkillOwners(SkillInstanceConfig skill)
    {
        HashSet<string> owners = new(StringComparer.Ordinal);
        if (_skills.TryGetValue(skill.Id, out HashSet<string>? byId))
        {
            owners.UnionWith(byId);
        }
        if (_skills.TryGetValue(skill.Name, out HashSet<string>? byName))
        {
            owners.UnionWith(byName);
        }
        return owners;
    }

    private static void Bind(Dictionary<string, HashSet<string>> index, string agentId, string resourceId)
    {
        if (!index.TryGetValue(resourceId, out HashSet<string>? owners))
        {
            owners = new HashSet<string>(StringComparer.Ordinal);
            index[resourceId] = owners;
        }
        owners.Add(agentId);
    }
}
