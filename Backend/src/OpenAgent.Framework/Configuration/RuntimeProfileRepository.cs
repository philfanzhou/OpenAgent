using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Framework.Entities;

namespace OpenAgent.Framework.Configuration;

internal sealed class RuntimeProfileRepository(IDbContextFactory<OpenAgentDbContext> contexts) : IRuntimeProfileRepository
{
    // 仓储注册为单例：轮次间复用读缓存（含负结果），写入/删除即时失效。
    private readonly TenantEntryCache _cache = new();

    public Task<RuntimeProfile?> GetAsync(string tenantId, string id, CancellationToken cancellationToken = default)
    {
        return _cache.GetOrAddAsync<RuntimeProfile, (RuntimeProfileRepository Self, string TenantId, string Id)>(
            tenantId, id, (this, tenantId, id),
            static (state, ct) => state.Self.ReadAsync(state.TenantId, state.Id, ct),
            cancellationToken);
    }

    private async Task<RuntimeProfile?> ReadAsync(string tenantId, string id, CancellationToken cancellationToken)
    {
        await using OpenAgentDbContext context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        RuntimeConfigurationEntity? entity = await context.RuntimeConfigurations.AsNoTracking()
            .SingleOrDefaultAsync(item => item.TenantId == tenantId && item.RuntimeId == id, cancellationToken).ConfigureAwait(false);
        return entity is null ? null : JsonSerializer.Deserialize<RuntimeProfile>(entity.DefinitionJson);
    }

    public async Task<IReadOnlyList<RuntimeProfile>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        string[] definitions = await context.RuntimeConfigurations.AsNoTracking().Where(item => item.TenantId == tenantId)
            .OrderBy(item => item.RuntimeId).Select(item => item.DefinitionJson).ToArrayAsync(cancellationToken).ConfigureAwait(false);
        return definitions.Select(json => JsonSerializer.Deserialize<RuntimeProfile>(json)!).ToArray();
    }

    public async Task<bool> SaveAsync(string tenantId, RuntimeProfile profile, bool createOnly = false, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        RuntimeConfigurationEntity? entity = await context.RuntimeConfigurations
            .SingleOrDefaultAsync(item => item.TenantId == tenantId && item.RuntimeId == profile.Id, cancellationToken).ConfigureAwait(false);
        try
        {
            if (createOnly && entity != null) return false;
            if (entity is null)
            {
                entity = new RuntimeConfigurationEntity { TenantId = tenantId, RuntimeId = profile.Id };
                context.RuntimeConfigurations.Add(entity);
            }
            entity.DefinitionJson = JsonSerializer.Serialize(profile);
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException ex) when (createOnly && ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return false;
        }
        finally
        {
            // 另一实例先创建成功时，本进程也可能还缓存着“不存在”。
            _cache.Invalidate(tenantId, profile.Id);
        }
    }

    public async Task<bool> DeleteAsync(string tenantId, string id, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        bool deleted = await context.RuntimeConfigurations.Where(item => item.TenantId == tenantId && item.RuntimeId == id)
            .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false) > 0;
        _cache.Invalidate(tenantId, id);
        return deleted;
    }
}
