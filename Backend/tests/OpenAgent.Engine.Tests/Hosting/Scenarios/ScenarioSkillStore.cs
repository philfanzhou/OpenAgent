using System.Text.Json;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Skills;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>
/// 进程内 Skill 定义仓储：与 PostgreSQL 实现一致，每次读取返回独立副本，
/// 登记项按 Id 稳定排序；支持发布新版本与下架（撤销）。
/// </summary>
internal sealed class ScenarioSkillStore : ISkillDefinitionRepository, OpenAgent.Engine.Abstractions.ISkillCatalogStore
{
    private readonly Dictionary<(string TenantId, string SkillId), SkillInstanceConfig> _skills = new();
    private readonly object _gate = new();

    internal int Reads { get; private set; }

    internal void Publish(SkillInstanceConfig skill)
    {
        lock (_gate)
        {
            _skills[(skill.TenantId, skill.Id)] = Clone(skill);
        }
    }

    internal bool Remove(string tenantId, string skillId)
    {
        lock (_gate)
        {
            return _skills.Remove((tenantId, skillId));
        }
    }

    public Task<IReadOnlyList<SkillInstanceConfig>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            Reads++;
            return Task.FromResult<IReadOnlyList<SkillInstanceConfig>>(_skills.Values
                .Where(skill => skill.TenantId == tenantId)
                .OrderBy(skill => skill.Id, StringComparer.Ordinal)
                .Select(Clone).ToArray());
        }
    }

    public Task<SkillInstanceConfig?> GetAsync(string tenantId, string skillId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_skills.TryGetValue((tenantId, skillId), out SkillInstanceConfig? skill) ? Clone(skill) : null);
        }
    }

    public Task UpsertAsync(SkillInstanceConfig skill, CancellationToken cancellationToken = default)
    {
        Publish(skill);
        return Task.CompletedTask;
    }

    Task OpenAgent.Engine.Abstractions.ISkillCatalogStore.PublishAsync(SkillInstanceConfig skill, CancellationToken cancellationToken)
    {
        Publish(skill);
        return Task.CompletedTask;
    }

    Task OpenAgent.Engine.Abstractions.ISkillCatalogStore.RemoveAsync(string tenantId, string skillId, CancellationToken cancellationToken)
    {
        Remove(tenantId, skillId);
        return Task.CompletedTask;
    }

    public Task<bool> DeleteAsync(string tenantId, string skillId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Remove(tenantId, skillId));

    private static SkillInstanceConfig Clone(SkillInstanceConfig skill) =>
        JsonSerializer.Deserialize<SkillInstanceConfig>(JsonSerializer.Serialize(skill))!;
}
