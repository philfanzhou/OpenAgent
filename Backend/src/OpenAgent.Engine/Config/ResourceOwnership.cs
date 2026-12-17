using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;
using OpenAgent.Engine.Abstractions;

namespace OpenAgent.Engine.Config;

/// <summary>
/// MCP server 与 Skill 目录项归属的管理侧读写。列表把尚未归类但仍靠旧绑定生效的条目换算成
/// 有效归属，并隐藏归属 Agent 全部无权限的条目；写入以有效归属为基线合并，调用方只能改自己
/// 有权限的 Agent 的归属。运行时是否可用由 Contracts 的 AgentOwnership 决定；响应里的归属只含
/// 调用方可见的 Agent，不泄露受限 Agent 的存在。
/// </summary>
internal sealed class ResourceOwnership(
    IAgentConfigRepository agents,
    IMcpConfigRepository mcp,
    ISkillCatalogStore skills)
{
    internal async Task<IReadOnlyList<string>> ListAgentIdsAsync(string tenantId, CancellationToken cancellationToken) =>
        (await agents.ListAsync(tenantId, cancellationToken).ConfigureAwait(false))
        .Select(entity => entity.AgentId)
        .Where(agentId => !string.IsNullOrWhiteSpace(agentId))
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)
        .ToArray();

    internal async Task<IReadOnlyList<McpServerConfig>> ListMcpAsync(
        string tenantId,
        AccessScope scope,
        CancellationToken cancellationToken)
    {
        LegacyBindings legacy = await ReadLegacyBindingsAsync(tenantId, cancellationToken).ConfigureAwait(false);
        List<McpServerConfig> result = [];
        foreach (McpServerConfig server in await mcp.ListAsync(tenantId, cancellationToken).ConfigureAwait(false))
        {
            // 空 TenantId 的存量 server 视为全局可见。
            if (!string.IsNullOrEmpty(server.TenantId)
                && !string.Equals(server.TenantId, tenantId, StringComparison.Ordinal))
            {
                continue;
            }
            IReadOnlyList<string>? owners = OwnershipRules.Effective(
                server.AgentIds, server.IsClassified, legacy.McpOwners(server.Name));
            if (OwnershipRules.IsVisible(owners, scope.Accessible))
            {
                result.Add(Response(server, owners, scope));
            }
        }
        return result;
    }

    /// <summary>不存在，或归属的 Agent 全部无权限时返回 null。</summary>
    internal async Task<McpServerConfig?> GetMcpAsync(
        string tenantId,
        string id,
        AccessScope scope,
        CancellationToken cancellationToken)
    {
        (McpServerConfig Server, IReadOnlyList<string>? Owners)? found = await FindMcpAsync(
            tenantId, id, scope, cancellationToken).ConfigureAwait(false);
        return found is { } entry ? Response(entry.Server, entry.Owners, scope) : null;
    }

    /// <summary>
    /// 保存 server 定义。请求未携带归属（AgentIds 为 null）时保持已存归属不变，新建的 server
    /// 视为通用；携带归属时按调用方的权限范围合并。已存在但对调用方不可见时返回 null。
    /// </summary>
    internal async Task<McpServerConfig?> SaveMcpAsync(
        string tenantId,
        McpServerConfig server,
        AccessScope scope,
        CancellationToken cancellationToken)
    {
        (McpServerConfig Server, IReadOnlyList<string>? Owners)? found = await FindMcpAsync(
            tenantId, server.Name, scope, cancellationToken).ConfigureAwait(false);
        if (found == null && await mcp.GetAsync(tenantId, server.Name, cancellationToken).ConfigureAwait(false) != null)
        {
            return null;
        }
        if (server.AgentIds == null && found is { } existing)
        {
            // 未携带归属：保持已存归属不变（包括仍未归类的行）。
            server.AgentIds = ToList(existing.Server.AgentIds);
            server.IsClassified = existing.Server.IsClassified;
        }
        else
        {
            server.AgentIds = ToList(OwnershipRules.Merge(server.AgentIds ?? [], found?.Owners, scope));
            server.IsClassified = true;
        }
        server.TenantId = tenantId;
        await mcp.SaveAsync(tenantId, server, cancellationToken).ConfigureAwait(false);
        return Response(server, server.AgentIds, scope);
    }

    /// <summary>设置归属：空列表表示通用，null 表示解除全部可见归属（不对任何 Agent 生效）。</summary>
    internal async Task<McpServerConfig?> SetMcpAgentsAsync(
        string tenantId,
        string id,
        IReadOnlyList<string>? agentIds,
        AccessScope scope,
        CancellationToken cancellationToken)
    {
        (McpServerConfig Server, IReadOnlyList<string>? Owners)? found = await FindMcpAsync(
            tenantId, id, scope, cancellationToken).ConfigureAwait(false);
        if (found is not { } entry)
        {
            return null;
        }
        // GetAsync 返回带读缓存的共享实例，必须克隆后再改写。
        McpServerConfig updated = Clone(entry.Server);
        Apply(updated, OwnershipRules.Merge(agentIds, entry.Owners, scope));
        await mcp.SaveAsync(tenantId, updated, cancellationToken).ConfigureAwait(false);
        return Response(updated, updated.AgentIds, scope);
    }

    /// <summary>删除要求对全部归属的 Agent 都有权限，否则抛出 <see cref="ResourceOwnershipException"/>。</summary>
    internal async Task<bool> DeleteMcpAsync(
        string tenantId,
        string id,
        AccessScope scope,
        CancellationToken cancellationToken)
    {
        (McpServerConfig Server, IReadOnlyList<string>? Owners)? found = await FindMcpAsync(
            tenantId, id, scope, cancellationToken).ConfigureAwait(false);
        if (found is not { } entry)
        {
            return false;
        }
        OwnershipRules.EnsureRemovable(entry.Owners, scope);
        return await mcp.DeleteAsync(tenantId, id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>已读取的 server 对调用方是否可见：归属里至少有一个 Agent 有权限。</summary>
    internal async Task<bool> IsVisibleAsync(
        string tenantId,
        McpServerConfig server,
        AccessScope scope,
        CancellationToken cancellationToken)
    {
        LegacyBindings legacy = await ReadLegacyBindingsAsync(tenantId, cancellationToken).ConfigureAwait(false);
        return OwnershipRules.IsVisible(
            OwnershipRules.Effective(server.AgentIds, server.IsClassified, legacy.McpOwners(server.Name)),
            scope.Accessible);
    }

    internal async Task<IReadOnlyList<SkillInstanceConfig>> ListSkillsAsync(
        string tenantId,
        AccessScope scope,
        CancellationToken cancellationToken)
    {
        LegacyBindings legacy = await ReadLegacyBindingsAsync(tenantId, cancellationToken).ConfigureAwait(false);
        List<SkillInstanceConfig> result = [];
        // 目录存储每次读取都返回独立实例，可以安全地改写响应里的归属。
        foreach (SkillInstanceConfig skill in await skills.ListAsync(tenantId, cancellationToken).ConfigureAwait(false))
        {
            IReadOnlyList<string>? owners = OwnershipRules.Effective(
                skill.AgentIds, skill.IsClassified, legacy.SkillOwners(skill));
            if (OwnershipRules.IsVisible(owners, scope.Accessible))
            {
                skill.AgentIds = Visible(owners, scope.Accessible);
                result.Add(skill);
            }
        }
        return result;
    }

    /// <summary>不存在，或归属的 Agent 全部无权限时返回 null。</summary>
    internal async Task<SkillInstanceConfig?> GetSkillAsync(
        string tenantId,
        string skillId,
        AccessScope scope,
        CancellationToken cancellationToken) =>
        (await ListSkillsAsync(tenantId, scope, cancellationToken).ConfigureAwait(false))
        .FirstOrDefault(skill => string.Equals(skill.Id, skillId, StringComparison.OrdinalIgnoreCase));

    /// <summary>把 Agent 追加到归属（上传到指定 Agent 时使用），已有归属保持不变。</summary>
    internal Task<SkillInstanceConfig?> AddSkillAgentAsync(
        string tenantId,
        string skillId,
        string agentId,
        AccessScope scope,
        CancellationToken cancellationToken) =>
        UpdateSkillAgentsAsync(tenantId, skillId, [agentId], append: true, scope, cancellationToken);

    /// <summary>设置归属：空列表表示通用，null 表示解除全部可见归属（不对任何 Agent 生效）。</summary>
    internal Task<SkillInstanceConfig?> SetSkillAgentsAsync(
        string tenantId,
        string skillId,
        IReadOnlyList<string>? agentIds,
        AccessScope scope,
        CancellationToken cancellationToken) =>
        UpdateSkillAgentsAsync(tenantId, skillId, agentIds, append: false, scope, cancellationToken);

    /// <summary>
    /// 删除前的检查：不可见返回 null；归属里有调用方无权限的 Agent 时抛出
    /// <see cref="ResourceOwnershipException"/>，避免连带删除别的 Agent 依赖的 Skill。
    /// </summary>
    internal async Task<SkillInstanceConfig?> RequireRemovableSkillAsync(
        string tenantId,
        string skillId,
        AccessScope scope,
        CancellationToken cancellationToken)
    {
        (SkillInstanceConfig Skill, IReadOnlyList<string>? Owners)? found = await FindSkillAsync(
            tenantId, skillId, scope, cancellationToken).ConfigureAwait(false);
        if (found is not { } entry)
        {
            return null;
        }
        OwnershipRules.EnsureRemovable(entry.Owners, scope);
        return entry.Skill;
    }

    private async Task<LegacyBindings> ReadLegacyBindingsAsync(string tenantId, CancellationToken cancellationToken)
    {
        LegacyBindings bindings = new();
        foreach (AgentConfigEntity entity in await agents.ListAsync(tenantId, cancellationToken).ConfigureAwait(false))
        {
            if (string.IsNullOrWhiteSpace(entity.AgentId))
            {
                continue;
            }
            foreach (string serverId in entity.Config.Mcp.EnabledServerIds)
                bindings.BindMcp(entity.AgentId, serverId);
            foreach (string skillId in entity.Config.Skills.EnabledSkills)
                bindings.BindSkill(entity.AgentId, skillId);
        }
        return bindings;
    }

    private async Task<(McpServerConfig Server, IReadOnlyList<string>? Owners)?> FindMcpAsync(
        string tenantId,
        string id,
        AccessScope scope,
        CancellationToken cancellationToken)
    {
        McpServerConfig? stored = await mcp.GetAsync(tenantId, id, cancellationToken).ConfigureAwait(false);
        if (stored == null
            || (!string.IsNullOrEmpty(stored.TenantId)
                && !string.Equals(stored.TenantId, tenantId, StringComparison.Ordinal)))
        {
            return null;
        }
        LegacyBindings legacy = await ReadLegacyBindingsAsync(tenantId, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<string>? owners = OwnershipRules.Effective(
            stored.AgentIds, stored.IsClassified, legacy.McpOwners(stored.Name));
        return OwnershipRules.IsVisible(owners, scope.Accessible) ? (stored, owners) : null;
    }

    private async Task<(SkillInstanceConfig Skill, IReadOnlyList<string>? Owners)?> FindSkillAsync(
        string tenantId,
        string skillId,
        AccessScope scope,
        CancellationToken cancellationToken)
    {
        SkillInstanceConfig? stored = await skills.GetAsync(tenantId, skillId, cancellationToken).ConfigureAwait(false);
        if (stored == null)
        {
            return null;
        }
        LegacyBindings legacy = await ReadLegacyBindingsAsync(tenantId, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<string>? owners = OwnershipRules.Effective(
            stored.AgentIds, stored.IsClassified, legacy.SkillOwners(stored));
        return OwnershipRules.IsVisible(owners, scope.Accessible) ? (stored, owners) : null;
    }

    private async Task<SkillInstanceConfig?> UpdateSkillAgentsAsync(
        string tenantId,
        string skillId,
        IReadOnlyList<string>? agentIds,
        bool append,
        AccessScope scope,
        CancellationToken cancellationToken)
    {
        (SkillInstanceConfig Skill, IReadOnlyList<string>? Owners)? found = await FindSkillAsync(
            tenantId, skillId, scope, cancellationToken).ConfigureAwait(false);
        if (found is not { } entry)
        {
            return null;
        }
        IReadOnlyList<string>? requested = append
            ? OwnershipRules.VisibleOwners(entry.Owners, scope.Accessible)
                .Concat(agentIds ?? [])
                .Distinct(StringComparer.Ordinal)
                .ToArray()
            : agentIds;
        Apply(entry.Skill, OwnershipRules.Merge(requested, entry.Owners, scope));
        await skills.PublishAsync(entry.Skill, cancellationToken).ConfigureAwait(false);
        entry.Skill.AgentIds = Visible(entry.Skill.AgentIds, scope.Accessible);
        return entry.Skill;
    }

    // 写入即视为已归类：解除全部归属后不会再回落到 Agent 的旧绑定列表。
    private static void Apply(McpServerConfig server, IReadOnlyList<string>? owners)
    {
        server.AgentIds = ToList(owners);
        server.IsClassified = true;
    }

    private static void Apply(SkillInstanceConfig skill, IReadOnlyList<string>? owners)
    {
        skill.AgentIds = ToList(owners);
        skill.IsClassified = true;
    }

    // IMcpConfigRepository 的 GetAsync 返回带缓存的共享实例，响应必须用独立副本。
    private static McpServerConfig Response(McpServerConfig server, IReadOnlyList<string>? owners, AccessScope scope)
    {
        McpServerConfig response = Clone(server);
        response.AgentIds = Visible(owners, scope.Accessible);
        return response;
    }

    // 未归类保持为 null，不能与通用的空列表混淆。
    private static List<string>? Visible(IReadOnlyList<string>? owners, IReadOnlySet<string> accessible) =>
        owners == null ? null : [.. OwnershipRules.VisibleOwners(owners, accessible)];

    private static McpServerConfig Clone(McpServerConfig server) => new()
    {
        TenantId = server.TenantId,
        Name = server.Name,
        Url = server.Url,
        Type = server.Type,
        ProtocolVersion = server.ProtocolVersion,
        AgentIds = ToList(server.AgentIds),
        IsClassified = server.IsClassified,
        DisabledTools = [.. server.DisabledTools]
    };

    private static List<string>? ToList(IReadOnlyList<string>? values) => values == null ? null : [.. values];
}
