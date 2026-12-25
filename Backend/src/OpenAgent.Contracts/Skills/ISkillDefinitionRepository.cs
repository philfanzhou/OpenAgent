using OpenAgent.Contracts.Configuration;

namespace OpenAgent.Contracts.Skills;

/// <summary>一份目录定义及对应的源码包。重建同名 Skill 后即使版本相同，对象键也会变化。</summary>
public sealed record SkillRevision(string CurrentVersion, string? ObjectKey)
{
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(skill))]
    public static SkillRevision? From(SkillInstanceConfig? skill) =>
        skill == null ? null : new(skill.CurrentVersion, skill.ObjectKey);
}

public interface ISkillDefinitionRepository
{
    Task<SkillInstanceConfig?> GetAsync(
        string tenantId,
        string skillId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SkillInstanceConfig>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>expected 为 null 只能新建。已有定义必须与写入者读取的版本和包一致。</summary>
    Task<bool> SaveAsync(
        SkillInstanceConfig skill,
        SkillRevision? expected,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(
        string tenantId,
        string skillId,
        SkillRevision expected,
        CancellationToken cancellationToken = default);
}
