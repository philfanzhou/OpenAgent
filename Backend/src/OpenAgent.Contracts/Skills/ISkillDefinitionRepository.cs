using OpenAgent.Contracts.Configuration;

namespace OpenAgent.Contracts.Skills;

public interface ISkillDefinitionRepository
{
    Task<SkillInstanceConfig?> GetAsync(
        string tenantId,
        string skillId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SkillInstanceConfig>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default);

    Task UpsertAsync(
        SkillInstanceConfig skill,
        CancellationToken cancellationToken = default);

    /// <summary>只更新授权检查时读取的目录项。条目被改写或删除时返回 false。</summary>
    Task<bool> TrySetEnabledAsync(SkillInstanceConfig expected, bool enabled, CancellationToken cancellationToken);

    Task<bool> DeleteAsync(
        string tenantId,
        string skillId,
        CancellationToken cancellationToken = default);
}
