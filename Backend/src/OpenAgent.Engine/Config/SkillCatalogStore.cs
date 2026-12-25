using System.Globalization;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Skills;
using OpenAgent.Engine.Abstractions;

namespace OpenAgent.Engine.Config;

/// <summary>
/// 租户 Skill 目录的单一实现：以 PostgreSQL 仓储（ISkillDefinitionRepository）
/// 为唯一定义来源，不再维护 Redis 或进程内派生缓存。
/// </summary>
internal sealed class SkillCatalogStore(ISkillDefinitionRepository repository) : ISkillCatalogStore
{
    public Task<IReadOnlyList<SkillInstanceConfig>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        ValidateTenant(tenantId);
        return repository.ListAsync(tenantId, cancellationToken);
    }

    public Task<SkillInstanceConfig?> GetAsync(
        string tenantId,
        string skillId,
        CancellationToken cancellationToken = default)
    {
        ValidateKey(tenantId, skillId);
        return repository.GetAsync(tenantId, skillId, cancellationToken);
    }

    public async Task PublishAsync(
        SkillInstanceConfig skill, SkillRevision? expected, CancellationToken cancellationToken = default)
    {
        ValidateKey(skill.TenantId, skill.Id);
        if (!Enum.IsDefined(skill.Status))
            throw new ResourceOwnershipException("Skill 发布状态只能是草稿、待审核或已发布。");
        long previous = 0;
        if (expected != null && (!long.TryParse(expected.CurrentVersion, NumberStyles.None,
                CultureInfo.InvariantCulture, out previous) || previous < 1 || previous == long.MaxValue))
            throw Conflict();
        skill.CurrentVersion = (previous + 1).ToString(CultureInfo.InvariantCulture);
        if (!await repository.SaveAsync(skill, expected, cancellationToken).ConfigureAwait(false))
            throw Conflict();
    }

    public async Task RemoveAsync(
        string tenantId, string skillId, SkillRevision expected, CancellationToken cancellationToken = default)
    {
        ValidateKey(tenantId, skillId);
        if (!await repository.DeleteAsync(tenantId, skillId, expected, cancellationToken).ConfigureAwait(false))
            throw Conflict();
    }

    internal static void CheckVersion(SkillInstanceConfig? skill, string? currentVersion)
    {
        if (currentVersion != null && skill?.CurrentVersion != currentVersion) throw Conflict();
    }

    internal static ResourceOwnershipException Conflict() =>
        new("Skill 已更新，请刷新后重试。", conflict: true);

    private static void ValidateKey(string tenantId, string skillId)
    {
        ValidateTenant(tenantId);
        if (string.IsNullOrWhiteSpace(skillId))
        {
            throw new ArgumentException("Skill id is required.", nameof(skillId));
        }
    }

    private static void ValidateTenant(string tenantId)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new ArgumentException("Tenant id is required.", nameof(tenantId));
        }
    }
}
