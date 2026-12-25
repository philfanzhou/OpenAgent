using System.Collections.Concurrent;
using OpenAgent.Contracts.Skills;
using System.Text.Json;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Engine.Abstractions;

namespace OpenAgent.Engine.Tests.TestDoubles;

/// <summary>
/// 内存 Skill 目录。与 PostgreSQL 实现一致，每次读取都返回独立副本，调用方改写读取结果
/// 不会影响已保存的定义。
/// </summary>
internal sealed class InMemorySkillCatalogStore : ISkillCatalogStore, ISkillDefinitionRepository
{
    private readonly ConcurrentDictionary<(string TenantId, string SkillId), SkillInstanceConfig> _skills = [];

    internal void Seed(SkillInstanceConfig skill) => _skills[(skill.TenantId, skill.Id)] = skill;

    public Task<IReadOnlyList<SkillInstanceConfig>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SkillInstanceConfig>>(_skills.Values
            .Where(skill => skill.TenantId == tenantId)
            .OrderBy(skill => skill.Id, StringComparer.Ordinal)
            .Select(Clone)
            .ToArray());

    public Task<SkillInstanceConfig?> GetAsync(
        string tenantId,
        string skillId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(_skills.TryGetValue((tenantId, skillId), out SkillInstanceConfig? skill) ? Clone(skill) : null);

    public Task PublishAsync(SkillInstanceConfig skill, CancellationToken cancellationToken = default)
    {
        skill.TenantId ??= string.Empty;
        _skills[(skill.TenantId, skill.Id)] = Clone(skill);
        return Task.CompletedTask;
    }

    public Task UpsertAsync(SkillInstanceConfig skill, CancellationToken cancellationToken = default) =>
        PublishAsync(skill, cancellationToken);

    public Task<bool> TrySetEnabledAsync(SkillInstanceConfig expected, bool enabled, CancellationToken cancellationToken)
    {
        var key = (expected.TenantId, expected.Id);
        if (!_skills.TryGetValue(key, out var current)
            || JsonSerializer.Serialize(current) != JsonSerializer.Serialize(expected))
            return Task.FromResult(false);
        var updated = Clone(current);
        updated.Enabled = enabled;
        return Task.FromResult(_skills.TryUpdate(key, updated, current));
    }

    public Task RemoveAsync(string tenantId, string skillId, CancellationToken cancellationToken = default) =>
        DeleteAsync(tenantId, skillId, cancellationToken);

    public Task<bool> DeleteAsync(string tenantId, string skillId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_skills.TryRemove((tenantId, skillId), out _));

    private static SkillInstanceConfig Clone(SkillInstanceConfig skill) =>
        JsonSerializer.Deserialize<SkillInstanceConfig>(JsonSerializer.Serialize(skill))!;
}
