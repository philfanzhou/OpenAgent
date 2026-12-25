using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Skills;
using OpenAgent.Framework.Entities;

namespace OpenAgent.Framework.Skills;

internal sealed class EfCoreSkillDefinitionRepository(
    IDbContextFactory<OpenAgentDbContext> contexts) : ISkillDefinitionRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<SkillInstanceConfig?> GetAsync(
        string tenantId,
        string skillId,
        CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext database = await contexts
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);
        SkillDefinitionEntity? entity = await database.SkillDefinitions
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.TenantId == tenantId
                    && item.SkillId == skillId
                    && item.Type == SkillTypes.AgentSkill,
                cancellationToken)
            .ConfigureAwait(false);
        return entity == null ? null : Map(entity);
    }

    public async Task<IReadOnlyList<SkillInstanceConfig>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext database = await contexts
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);
        IQueryable<SkillDefinitionEntity> query = database.SkillDefinitions
            .AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.Type == SkillTypes.AgentSkill);

        List<SkillDefinitionEntity> entities = await query
            .OrderBy(item => item.SkillId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return entities.Select(Map).ToList().AsReadOnly();
    }

    public async Task<bool> SaveAsync(
        SkillInstanceConfig skill,
        SkillRevision? expected,
        CancellationToken cancellationToken = default)
    {
        Validate(skill);
        await using var database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        string payload = JsonSerializer.Serialize(skill, JsonOptions);
        if (expected != null)
        {
            var row = await MatchAsync(database, skill.TenantId, skill.Id, expected, cancellationToken).ConfigureAwait(false);
            if (row == null) return false;
            var now = DateTimeOffset.UtcNow;
            return await row.ExecuteUpdateAsync(set => set
                .SetProperty(item => item.SourceType, skill.SourceType)
                .SetProperty(item => item.DefinitionJson, payload)
                .SetProperty(item => item.UpdatedAt, now), cancellationToken).ConfigureAwait(false) == 1;
        }

        database.SkillDefinitions.Add(new SkillDefinitionEntity
        {
            TenantId = skill.TenantId,
            SkillId = skill.Id,
            Type = skill.Type,
            SourceType = skill.SourceType,
            DefinitionJson = payload,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        try
        {
            await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return false;
        }
    }

    public async Task<bool> DeleteAsync(
        string tenantId,
        string skillId,
        SkillRevision expected,
        CancellationToken cancellationToken = default)
    {
        await using var database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var row = await MatchAsync(database, tenantId, skillId, expected, cancellationToken).ConfigureAwait(false);
        return row != null && await row.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    // 版本检查覆盖调用方读取到提交的间隔，原始 jsonb 比较覆盖本次读取与 UPDATE/DELETE 的间隔。
    private static async Task<IQueryable<SkillDefinitionEntity>?> MatchAsync(
        OpenAgentDbContext database, string tenantId, string skillId, SkillRevision expected, CancellationToken ct)
    {
        var row = database.SkillDefinitions.Where(item => item.TenantId == tenantId
            && item.SkillId == skillId && item.Type == SkillTypes.AgentSkill);
        var existing = await row.AsNoTracking().SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (existing == null || SkillRevision.From(Map(existing)) != expected) return null;
        return row.Where(item => item.DefinitionJson == existing.DefinitionJson);
    }

    private static SkillInstanceConfig Map(SkillDefinitionEntity entity)
    {
        SkillInstanceConfig skill = JsonSerializer.Deserialize<SkillInstanceConfig>(
            entity.DefinitionJson,
            JsonOptions) ?? throw new InvalidOperationException(
                $"Skill definition '{entity.SkillId}' is invalid.");
        skill.TenantId = entity.TenantId;
        skill.Id = entity.SkillId;
        skill.Type = entity.Type;
        skill.SourceType = entity.SourceType;
        return skill;
    }

    private static void Validate(SkillInstanceConfig skill)
    {
        if (string.IsNullOrWhiteSpace(skill.TenantId)
            || string.IsNullOrWhiteSpace(skill.Id)
            || !string.Equals(skill.Type, SkillTypes.AgentSkill, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(skill.SourceType))
        {
            throw new ArgumentException("Skill tenant, id, type and source type are required.", nameof(skill));
        }
    }
}
