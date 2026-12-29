using Microsoft.EntityFrameworkCore;
using Npgsql;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Framework.Entities;

namespace OpenAgent.Framework.Configuration;

internal sealed class LlmConfigRepository(
    IDbContextFactory<OpenAgentDbContext> contexts) : ILlmConfigRepository
{
    public async Task<LlmProviderProfile?> GetAsync(
        string tenantId,
        string profileId,
        CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext context = await contexts
            .CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        LlmConfigurationEntity? entity = await context.LlmConfigurations
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.TenantId == tenantId && item.ProfileId == profileId,
                cancellationToken).ConfigureAwait(false);
        return entity == null ? null : Map(entity);
    }

    public async Task<IReadOnlyList<LlmProviderProfile>> ListAsync(
        string? tenantId = null,
        CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext context = await contexts
            .CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        IQueryable<LlmConfigurationEntity> query = context.LlmConfigurations.AsNoTracking();
        if (tenantId is not null)
        {
            query = query.Where(item => item.TenantId == tenantId);
        }

        LlmConfigurationEntity[] entities = await query
            .OrderBy(item => item.TenantId)
            .ThenBy(item => item.ProfileId)
            .ToArrayAsync(cancellationToken).ConfigureAwait(false);
        return entities.Select(Map).ToArray();
    }

    public async Task<bool> TryCreateAsync(string tenantId, LlmProviderProfile profile, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (await context.LlmConfigurations.AnyAsync(item => item.TenantId == tenantId && item.ProfileId == profile.Id,
                cancellationToken).ConfigureAwait(false)) return false;
        var entity = new LlmConfigurationEntity { TenantId = tenantId, ProfileId = profile.Id };
        Apply(entity, profile);
        context.LlmConfigurations.Add(entity);
        try
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return false;
        }
    }

    public async Task<LlmProviderProfile> UpsertAsync(
        string tenantId,
        string profileId,
        LlmProviderProfile profile,
        CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext context = await contexts
            .CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        LlmConfigurationEntity? entity = await context.LlmConfigurations
            .SingleOrDefaultAsync(item => item.TenantId == tenantId && item.ProfileId == profileId,
                cancellationToken).ConfigureAwait(false);
        if (entity == null)
        {
            entity = new LlmConfigurationEntity { TenantId = tenantId, ProfileId = profileId };
            context.LlmConfigurations.Add(entity);
        }
        Apply(entity, profile);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Map(entity);
    }

    private static void Apply(LlmConfigurationEntity entity, LlmProviderProfile profile)
    {
        entity.Name = profile.Name;
        entity.Format = profile.Format;
        entity.ModelId = profile.ModelId;
        entity.Endpoint = profile.Endpoint;
        entity.ApiKey = profile.ApiKey;
        entity.Temperature = profile.Temperature;
        entity.ContextTokens = profile.ContextTokens;
        entity.Modality = profile.Modality;
        entity.UpdatedAt = DateTimeOffset.UtcNow;
    }

    public async Task<bool> DeleteAsync(
        string tenantId,
        string profileId,
        CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext context = await contexts
            .CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        int deleted = await context.LlmConfigurations
            .Where(item => item.TenantId == tenantId && item.ProfileId == profileId)
            .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        return deleted > 0;
    }

    private static LlmProviderProfile Map(LlmConfigurationEntity entity) => new()
    {
        TenantId = entity.TenantId,
        Id = entity.ProfileId,
        Name = entity.Name,
        Format = entity.Format,
        ModelId = entity.ModelId,
        Endpoint = entity.Endpoint,
        ApiKey = entity.ApiKey,
        Temperature = entity.Temperature,
        ContextTokens = entity.ContextTokens,
        Modality = entity.Modality
    };
}
