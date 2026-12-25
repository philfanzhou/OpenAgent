using System.Collections.Concurrent;
using OpenAgent.Contracts.Skills;
using System.Text.Json;
using OpenAgent.Engine.Config;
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

    internal List<SkillInstanceConfig> Published { get; } = [];

    public Task PublishAsync(SkillInstanceConfig skill, SkillRevision? expected = null,
        CancellationToken cancellationToken = default) =>
        new SkillCatalogStore(this).PublishAsync(skill, expected, cancellationToken);

    public Task<bool> SaveAsync(SkillInstanceConfig skill, SkillRevision? expected, CancellationToken cancellationToken = default)
    {
        var key = (skill.TenantId, skill.Id);
        lock (_skills)
        {
            if (SkillRevision.From(_skills.GetValueOrDefault(key)) != expected) return Task.FromResult(false);
            _skills[key] = Clone(skill);
            Published.Add(skill);
            return Task.FromResult(true);
        }
    }

    public Task RemoveAsync(string tenantId, string skillId, SkillRevision expected,
        CancellationToken cancellationToken = default) =>
        new SkillCatalogStore(this).RemoveAsync(tenantId, skillId, expected, cancellationToken);

    public Task<bool> DeleteAsync(string tenantId, string skillId, SkillRevision expected,
        CancellationToken cancellationToken = default)
    {
        var key = (tenantId, skillId);
        lock (_skills)
        {
            return Task.FromResult(SkillRevision.From(_skills.GetValueOrDefault(key)) == expected
                && _skills.TryRemove(key, out _));
        }
    }

    private static SkillInstanceConfig Clone(SkillInstanceConfig skill) =>
        JsonSerializer.Deserialize<SkillInstanceConfig>(JsonSerializer.Serialize(skill))!;
}
