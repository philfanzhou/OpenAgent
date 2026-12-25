using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;
using OpenAgent.Contracts.Skills;
using OpenAgent.Engine.Abstractions;

namespace OpenAgent.Engine.Config;

/// <summary>
/// MCP 与 Skill 按有效归属（含旧绑定）过滤。用户只能查看和修改自己有权限的归属。
/// 修改 MCP 定义、删除或调整工具策略会影响所有绑定方，要求能管理全部归属。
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

    // Agent 配置兼容旧客户端，但不能从旧 ID 或同名内联副本泄露已改归属的 MCP。
    internal async Task FilterAgentMcpAsync(AgentConfigEntity response, CancellationToken cancellationToken)
    {
        var config = response.Config.Mcp;
        var catalog = await mcp.ListAsync(response.TenantId, cancellationToken).ConfigureAwait(false);
        var registered = catalog.Select(server => server.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        config.Servers.RemoveAll(server => registered.Contains(server.Name));
        if (config.EnabledServerIds.Count == 0) return;
        var legacy = await ReadLegacyBindingsAsync(response.TenantId, cancellationToken).ConfigureAwait(false);
        foreach (var server in catalog)
        {
            var owners = OwnershipRules.Effective(server.AgentIds, server.IsClassified, legacy.McpOwners(server.Name));
            if (!AgentOwnership.Allows(owners, response.AgentId))
                config.EnabledServerIds.RemoveAll(id => string.Equals(server.Name, id, StringComparison.OrdinalIgnoreCase));
        }
    }

    internal async Task<IReadOnlyList<McpServerView>> ListMcpAsync(
        string tenantId,
        AccessScope scope,
        CancellationToken cancellationToken)
    {
        LegacyBindings legacy = await ReadLegacyBindingsAsync(tenantId, cancellationToken).ConfigureAwait(false);
        List<McpServerView> result = [];
        foreach (McpServerConfig server in await mcp.ListAsync(tenantId, cancellationToken).ConfigureAwait(false))
        {
            if (VisibleMcpOwners(tenantId, server, legacy, scope) is { } owners)
            {
                result.Add(new McpServerView(server, owners, scope.Accessible));
            }
        }
        return result;
    }

    internal async Task<McpServerView?> GetMcpAsync(
        string tenantId,
        string id,
        AccessScope scope,
        CancellationToken cancellationToken)
    {
        var entry = await FindMcpAsync(tenantId, id, scope, cancellationToken).ConfigureAwait(false);
        return entry is { } found ? new McpServerView(found.Server, found.Owners, scope.Accessible) : null;
    }

    internal async Task<McpServerView?> SaveMcpAsync(
        string tenantId,
        McpServerConfig server,
        AccessScope scope,
        CancellationToken cancellationToken,
        IAgentSecretResolver? secrets = null,
        bool? expectedExists = null)
    {
        var stored = await mcp.GetCurrentAsync(tenantId, server.Name, cancellationToken).ConfigureAwait(false);
        var owners = stored == null ? null :
            await VisibleMcpOwnersAsync(tenantId, stored, scope, cancellationToken).ConfigureAwait(false);
        if (stored != null && owners == null) return null;
        // 新建不覆盖同名服务，编辑不把刚被删除的专属服务重建为通用。
        if (expectedExists.HasValue && expectedExists.Value != (stored != null))
            throw McpConflict();
        OwnershipRules.EnsureRemovable(owners, scope);
        if (PrepareToken(server, stored) is { } issue)
            throw new ResourceOwnershipException(issue);
        if (server.TokenHeader != null)
        {
            server.Token = string.IsNullOrEmpty(server.Token) ? stored!.Token
                : await (secrets ?? throw new ResourceOwnershipException("无法安全保存 MCP Token。"))
                    .ProtectAsync(tenantId, server.Token, cancellationToken).ConfigureAwait(false);
        }
        if (server.AgentIds == null && stored != null)
        {
            // 未携带归属时仍保留旧绑定，不能隐式变成通用。
            server.AgentIds = ToList(stored.AgentIds);
            server.IsClassified = stored.IsClassified;
        }
        else
        {
            server.AgentIds = ToList(OwnershipRules.Merge(server.AgentIds, owners, scope));
            server.IsClassified = true;
        }
        server.TenantId = tenantId;
        if (!await mcp.SaveAsync(tenantId, server, stored, cancellationToken).ConfigureAwait(false))
            throw McpConflict();
        return new McpServerView(server, server.AgentIds ?? owners, scope.Accessible);
    }

    internal async Task<McpBindingUpdate?> SetMcpAgentsAsync(
        string tenantId,
        string id,
        IReadOnlyList<string>? agentIds,
        AccessScope scope,
        CancellationToken cancellationToken,
        string? selectedAgent = null)
    {
        if (selectedAgent != null && !scope.Accessible.SetEquals([selectedAgent])) return null;
        var found = await FindMcpAsync(tenantId, id, scope, cancellationToken).ConfigureAwait(false);
        if (found is not { } entry) return null;
        McpServerConfig updated = Clone(entry.Server);
        // Agent 编辑器只能移除自己的绑定。全局目录的清空表示恢复通用，不能清掉隐藏归属。
        updated.AgentIds = selectedAgent != null && agentIds is not { Count: > 0 }
            ? entry.Owners.Where(owner => owner != selectedAgent).ToList()
            : ToList(OwnershipRules.Merge(agentIds, entry.Owners, scope));
        updated.IsClassified = true;
        if (!await mcp.SaveAsync(tenantId, updated, entry.Server, cancellationToken).ConfigureAwait(false))
            throw McpConflict();
        return new McpBindingUpdate(OwnershipRules.IsVisible(updated.AgentIds, scope.Accessible)
            ? new McpServerView(updated, updated.AgentIds, scope.Accessible) : null);
    }

    internal async Task<bool> DeleteMcpAsync(
        string tenantId,
        string id,
        AccessScope scope,
        CancellationToken cancellationToken)
    {
        var found = await FindMcpAsync(tenantId, id, scope, cancellationToken).ConfigureAwait(false);
        if (found is not { } entry) return false;
        OwnershipRules.EnsureRemovable(entry.Owners, scope);
        if (!await mcp.DeleteAsync(tenantId, entry.Server, cancellationToken).ConfigureAwait(false))
            throw McpConflict();
        return true;
    }

    private static ResourceOwnershipException McpConflict() =>
        new("MCP 配置已更新，请刷新后重试。", conflict: true);

    // 校验按交集进行，保留完整名单用于写权限判断，响应由 McpServerView 过滤。
    private static IReadOnlyList<string>? VisibleMcpOwners(
        string tenantId, McpServerConfig server, LegacyBindings legacy, AccessScope scope)
    {
        if (!string.IsNullOrEmpty(server.TenantId) && server.TenantId != tenantId) return null;
        var owners = OwnershipRules.Effective(server.AgentIds, server.IsClassified, legacy.McpOwners(server.Name));
        return OwnershipRules.IsVisible(owners, scope.Accessible) ? owners : null;
    }

    internal async Task<IReadOnlyList<string>?> VisibleMcpOwnersAsync(
        string tenantId, McpServerConfig server, AccessScope scope, CancellationToken cancellationToken) =>
        VisibleMcpOwners(tenantId, server,
            await ReadLegacyBindingsAsync(tenantId, cancellationToken).ConfigureAwait(false), scope);

    internal async Task<(McpServerConfig Server, IReadOnlyList<string> Owners)?> FindMcpAsync(
        string tenantId, string id, AccessScope scope, CancellationToken cancellationToken)
    {
        var stored = await mcp.GetCurrentAsync(tenantId, id, cancellationToken).ConfigureAwait(false);
        if (stored == null || stored.Name != id) return null;
        var owners = await VisibleMcpOwnersAsync(tenantId, stored, scope, cancellationToken).ConfigureAwait(false);
        return owners == null ? null : (stored, owners);
    }

    internal async Task<IReadOnlyList<SkillInstanceConfig>> ListSkillsAsync(
        string tenantId,
        AccessScope scope,
        CancellationToken cancellationToken)
    {
        LegacyBindings legacy = await ReadLegacyBindingsAsync(tenantId, cancellationToken).ConfigureAwait(false);
        List<SkillInstanceConfig> result = [];
        foreach (SkillInstanceConfig skill in await skills.ListAsync(tenantId, cancellationToken).ConfigureAwait(false))
        {
            var owners = OwnershipRules.Effective(
                skill.AgentIds, skill.IsClassified, legacy.SkillOwners(skill));
            if (OwnershipRules.IsVisible(owners, scope.Accessible))
            {
                result.Add(skill.ForViewer(owners, scope.Accessible));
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

    /// <summary>设置归属：空列表表示通用，null 同样恢复通用。</summary>
    internal Task<SkillInstanceConfig?> SetSkillAgentsAsync(
        string tenantId,
        string skillId,
        IReadOnlyList<string>? agentIds,
        AccessScope scope,
        CancellationToken cancellationToken,
        string? currentVersion = null) =>
        UpdateSkillAgentsAsync(tenantId, skillId, agentIds, append: false, scope, cancellationToken, currentVersion);

    internal async Task<SkillInstanceConfig?> SetSkillStatusAsync(
        string tenantId,
        string skillId,
        SkillPublishStatus status,
        string currentVersion,
        AccessScope scope,
        CancellationToken cancellationToken)
    {
        var found = await FindSkillAsync(tenantId, skillId, scope, cancellationToken).ConfigureAwait(false);
        if (found is not { } entry) return null;
        OwnershipRules.EnsureRemovable(entry.Owners, scope);
        SkillCatalogStore.CheckVersion(entry.Skill, currentVersion);
        entry.Skill.Status = status;
        await skills.PublishAsync(entry.Skill, SkillRevision.From(entry.Skill), cancellationToken).ConfigureAwait(false);
        return entry.Skill.ForViewer(entry.Owners, scope.Accessible);
    }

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
        (SkillInstanceConfig Skill, IReadOnlyList<string> Owners)? found = await FindSkillAsync(
            tenantId, skillId, scope, cancellationToken).ConfigureAwait(false);
        if (found is not { } entry)
        {
            return null;
        }
        OwnershipRules.EnsureRemovable(entry.Owners, scope);
        return entry.Skill.ForViewer(entry.Owners, scope.Accessible);
    }

    private Task<LegacyBindings> ReadLegacyBindingsAsync(string tenantId, CancellationToken cancellationToken) =>
        LegacyBindings.LoadAsync(agents, tenantId, cancellationToken);

    private async Task<(SkillInstanceConfig Skill, IReadOnlyList<string> Owners)?> FindSkillAsync(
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
        var owners = OwnershipRules.Effective(
            stored.AgentIds, stored.IsClassified, legacy.SkillOwners(stored));
        return OwnershipRules.IsVisible(owners, scope.Accessible) ? (stored, owners) : null;
    }

    private async Task<SkillInstanceConfig?> UpdateSkillAgentsAsync(
        string tenantId,
        string skillId,
        IReadOnlyList<string>? agentIds,
        bool append,
        AccessScope scope,
        CancellationToken cancellationToken,
        string? currentVersion = null)
    {
        (SkillInstanceConfig Skill, IReadOnlyList<string> Owners)? found = await FindSkillAsync(
            tenantId, skillId, scope, cancellationToken).ConfigureAwait(false);
        if (found is not { } entry)
        {
            return null;
        }
        SkillCatalogStore.CheckVersion(entry.Skill, currentVersion);
        IReadOnlyList<string>? requested = append
            ? OwnershipRules.VisibleOwners(entry.Owners, scope.Accessible)
                .Concat(agentIds ?? [])
                .Distinct(StringComparer.Ordinal)
                .ToArray()
            : agentIds;
        // 显式归类后，即使解除全部绑定也不再回落到旧绑定。
        entry.Skill.AgentIds = ToList(OwnershipRules.Merge(requested, entry.Owners, scope));
        entry.Skill.IsClassified = true;
        await skills.PublishAsync(entry.Skill, SkillRevision.From(entry.Skill), cancellationToken).ConfigureAwait(false);
        return entry.Skill.ForViewer(entry.Skill.AgentIds ?? [], scope.Accessible);
    }

    internal static string? PrepareToken(McpServerConfig server, McpServerConfig? existing)
    {
        // New profiles require explicit authentication opt-in. Legacy edits omit the header.
        if (server.TokenHeader == "None" || (server.TokenHeader == null && existing?.TokenHeader == null))
        {
            server.Token = server.TokenHeader = null;
            return null;
        }
        server.Token = server.Token?.Trim();
        server.TokenHeader ??= existing?.TokenHeader;
        if (server.TokenHeader == null) return null;
        if (server.TokenHeader is not ("Authorization" or "X-API-Key")) return "不支持该 MCP 认证方式。";
        if (!Uri.TryCreate(server.Url, UriKind.Absolute, out var endpoint)
            || endpoint.Scheme is not ("https" or "http") || endpoint.UserInfo.Length != 0)
            return "请填写有效的 MCP 服务地址。";
        if (!string.IsNullOrEmpty(server.Token))
            return McpCredential.IsValid(server.Token) ? null : "Token 不能包含空格或控制字符。";
        if (existing?.TokenHeader != server.TokenHeader || string.IsNullOrEmpty(existing.Token))
            return "请填写 MCP Token。";
        return existing.Url == server.Url ? null : "更换 MCP 地址后请重新输入 Token。";
    }

    private static McpServerConfig Clone(McpServerConfig server) => new()
    {
        TenantId = server.TenantId,
        Name = server.Name,
        Url = server.Url,
        Type = server.Type,
        TokenHeader = server.TokenHeader,
        Token = server.Token,
        ProtocolVersion = server.ProtocolVersion,
        AgentIds = ToList(server.AgentIds),
        IsClassified = server.IsClassified,
        DisabledTools = [.. server.DisabledTools]
    };

    private static List<string>? ToList(IReadOnlyList<string>? values) => values == null ? null : [.. values];
}
