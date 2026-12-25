using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Framework.Entities;

namespace OpenAgent.Framework.Configuration;

internal sealed class McpConfigRepository(IDbContextFactory<OpenAgentDbContext> contexts) : IMcpConfigRepository
{
    // 仓储注册为单例：轮次间复用读缓存（含负结果），写入/删除即时失效。
    private readonly TenantEntryCache _cache = new();

    public Task<McpServerConfig?> GetAsync(string tenantId, string id, CancellationToken cancellationToken = default)
    {
        return _cache.GetOrAddAsync(tenantId, id, ct => ReadAsync(tenantId, id, ct), cancellationToken);
    }

    public Task<McpServerConfig?> GetCurrentAsync(string tenantId, string id, CancellationToken cancellationToken = default)
        => ReadAsync(tenantId, id, cancellationToken);

    private async Task<McpServerConfig?> ReadAsync(string tenantId, string id, CancellationToken cancellationToken)
    {
        await using OpenAgentDbContext context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        McpConfigurationEntity? entity = await context.McpConfigurations.AsNoTracking()
            .SingleOrDefaultAsync(item => item.TenantId == tenantId && item.Name == id, cancellationToken).ConfigureAwait(false);
        return entity is null ? null : JsonSerializer.Deserialize<McpServerConfig>(entity.DefinitionJson);
    }

    public async Task<IReadOnlyList<McpServerConfig>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        string[] definitions = await context.McpConfigurations.AsNoTracking().Where(item => item.TenantId == tenantId)
            .OrderBy(item => item.Name).Select(item => item.DefinitionJson).ToArrayAsync(cancellationToken).ConfigureAwait(false);
        return definitions.Select(json => JsonSerializer.Deserialize<McpServerConfig>(json)!).ToArray();
    }

    public async Task<bool> SetToolAsync(string tenantId, McpServerConfig expected, string name, bool enabled, CancellationToken cancellationToken)
    {
        await using OpenAgentDbContext db = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var row = db.McpConfigurations.Where(item => item.TenantId == tenantId && item.Name == expected.Name);
        string? original = await row.Select(item => item.DefinitionJson).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (original is null) return false;
        var server = JsonSerializer.Deserialize<McpServerConfig>(original)!;
        if (server.Revision.GetValueOrDefault() != expected.Revision.GetValueOrDefault()
            || server.Url != expected.Url || server.Type != expected.Type || server.ProtocolVersion != expected.ProtocolVersion)
            return false;
        HashSet<string> disabled = new(server.DisabledTools, StringComparer.Ordinal);
        if (enabled) disabled.Remove(name);
        else disabled.Add(name);
        server.DisabledTools = disabled.Order(StringComparer.Ordinal).ToArray();
        string updated = JsonSerializer.Serialize(server);
        int changed = await row.Where(item => item.DefinitionJson == original)
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.DefinitionJson, updated), cancellationToken).ConfigureAwait(false);
        _cache.Invalidate(tenantId, server.Name);
        return changed == 1;
    }

    public async Task SaveAsync(string tenantId, McpServerConfig server, McpServerConfig? expected, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        McpConfigurationEntity? entity = await context.McpConfigurations
            .SingleOrDefaultAsync(item => item.TenantId == tenantId && item.Name == server.Name, cancellationToken).ConfigureAwait(false);
        if ((entity is null) != (expected is null)) throw new ResourceConflictException();
        if (entity is null)
        {
            entity = new McpConfigurationEntity { TenantId = tenantId, Name = server.Name };
            context.McpConfigurations.Add(entity);
        }
        server.TenantId = tenantId;
        for (int attempt = 0; ; attempt++)
        {
            // Preserve the stored policy on edits, including after a concurrent toggle.
            if (expected != null)
            {
                var current = JsonSerializer.Deserialize<McpServerConfig>(entity.DefinitionJson)!;
                server.DisabledTools = current.DisabledTools;
                current.DisabledTools = expected.DisabledTools;
                if (JsonSerializer.Serialize(current) != JsonSerializer.Serialize(expected))
                    throw new ResourceConflictException();
            }
            entity.DefinitionJson = JsonSerializer.Serialize(server);
            try
            {
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                break;
            }
            catch (DbUpdateConcurrencyException) when (attempt == 0)
            {
                await context.Entry(entity).ReloadAsync(cancellationToken).ConfigureAwait(false);
                if (context.Entry(entity).State == EntityState.Detached) throw new ResourceConflictException();
            }
            catch (DbUpdateConcurrencyException)
            {
                throw new ResourceConflictException();
            }
            catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
            {
                throw new ResourceConflictException();
            }
        }
        _cache.Invalidate(tenantId, server.Name);
    }

    public async Task<bool> DeleteAsync(string tenantId, McpServerConfig expected, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var entity = await context.McpConfigurations.SingleOrDefaultAsync(
            item => item.TenantId == tenantId && item.Name == expected.Name, cancellationToken).ConfigureAwait(false);
        if (entity == null) return false;
        var current = JsonSerializer.Deserialize<McpServerConfig>(entity.DefinitionJson);
        if (JsonSerializer.Serialize(current) != JsonSerializer.Serialize(expected)) throw new ResourceConflictException();
        context.McpConfigurations.Remove(entity);
        try
        {
            // DefinitionJson is a concurrency token, including between this read and DELETE.
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ResourceConflictException();
        }
        _cache.Invalidate(tenantId, expected.Name);
        return true;
    }
}
