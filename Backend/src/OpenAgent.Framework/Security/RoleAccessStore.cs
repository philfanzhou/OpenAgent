using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using OpenAgent.Contracts.Security;
using OpenAgent.Framework.Entities;

namespace OpenAgent.Framework.Security;

internal sealed class RoleAccessStore(IDbContextFactory<OpenAgentDbContext> contexts) : IRoleAccessStore
{
    public async Task<bool> RegisterSsoUserAsync(
        string tenantId, SsoIdentity identity, string username, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using IDbContextTransaction transaction = await database.Database
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        await database.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO openagent.sso_user_roles ("TenantId", "Id", "Issuer", "Subject", "Username", "Revision")
            VALUES ({tenantId}, {Guid.NewGuid()}, {identity.Issuer}, {identity.Subject}, {username}, 0)
            ON CONFLICT ("TenantId", "Issuer", "Subject") DO UPDATE
            SET "Username" = EXCLUDED."Username"
            WHERE sso_user_roles."Username" IS DISTINCT FROM EXCLUDED."Username"
            """, cancellationToken).ConfigureAwait(false);
        await database.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO openagent.role_access_administrators ("TenantId", "UserId")
            SELECT account."TenantId", account."Id"
            FROM openagent.sso_user_roles AS account
            WHERE account."TenantId" = {tenantId} AND account."Issuer" = {identity.Issuer}
                AND account."Subject" = {identity.Subject}
                AND NOT EXISTS (
                    SELECT 1 FROM openagent.role_access_administrators WHERE "TenantId" = {tenantId})
            ON CONFLICT ("TenantId") DO NOTHING
            """, cancellationToken).ConfigureAwait(false);

        // Read again after the insert so a concurrent winner is visible to this transaction.
        bool isAdministrator = await IsAdministratorAsync(database, tenantId, identity, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return isAdministrator;
    }

    public async Task<bool> IsAdministratorAsync(
        string tenantId, SsoIdentity identity, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await IsAdministratorAsync(database, tenantId, identity, cancellationToken).ConfigureAwait(false);
    }

    private static Task<bool> IsAdministratorAsync(
        OpenAgentDbContext database, string tenantId, SsoIdentity identity, CancellationToken cancellationToken) =>
        database.RoleAccessAdministrators.AnyAsync(admin => admin.TenantId == tenantId
            && database.SsoUserRoles.Any(account => account.TenantId == admin.TenantId && account.Id == admin.UserId
                && account.Issuer == identity.Issuer && account.Subject == identity.Subject), cancellationToken);

    public async Task<UserRolePage> ListUsersAsync(
        string tenantId, string? search, int skip, int take, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        IQueryable<SsoUserRoleEntity> query = database.SsoUserRoles.AsNoTracking().Where(item => item.TenantId == tenantId);
        if (!string.IsNullOrWhiteSpace(search))
        {
            string escaped = search.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
            string pattern = $"%{escaped}%";
            query = query.Where(item => EF.Functions.ILike(item.Username, pattern, "\\")
                || EF.Functions.ILike(item.Subject, pattern, "\\"));
        }

        List<UserRoleAssignment> users = await query.OrderBy(item => item.Username).ThenBy(item => item.Id)
            .Skip(skip).Take(take + 1)
            .Select(item => new UserRoleAssignment(
                item.Id, item.Issuer, item.Subject, item.Username, item.RoleId, item.Revision))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        bool hasMore = users.Count > take;
        if (hasMore)
        {
            users.RemoveAt(take);
        }
        return new UserRolePage(users, hasMore);
    }

    public async Task<IReadOnlyList<AccessRole>> ListRolesAsync(
        string tenantId, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await database.AccessRoles.AsNoTracking().Where(item => item.TenantId == tenantId)
            .OrderBy(item => item.Name).Select(item => new AccessRole(item.Id, item.Name))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AgentRolePolicy>> ListPoliciesAsync(
        string tenantId, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await database.AgentRolePolicies.AsNoTracking().Where(item => item.TenantId == tenantId)
            .Select(item => new AgentRolePolicy(item.AgentId, item.Restricted,
                item.Permissions.OrderBy(permission => permission.RoleId).Select(permission => permission.RoleId).ToArray(),
                item.Revision))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<AccessRole?> CreateRoleAsync(
        string tenantId, string name, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        AccessRoleEntity role = new() { TenantId = tenantId, Id = Guid.NewGuid(), Name = name, NormalizedName = name.ToUpperInvariant() };
        database.AccessRoles.Add(role);
        try
        {
            await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new AccessRole(role.Id, role.Name);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return null;
        }
    }

    public async Task<RoleAccessWriteResult> SetUserRoleAsync(
        string tenantId, Guid userId, Guid? roleId, long expectedRevision, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        IQueryable<SsoUserRoleEntity> users = database.SsoUserRoles.Where(item => item.TenantId == tenantId && item.Id == userId);
        long? revision = await users.Select(item => (long?)item.Revision)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (revision is null)
        {
            return RoleAccessWriteResult.NotFound;
        }
        if (revision != expectedRevision)
        {
            return RoleAccessWriteResult.Conflict;
        }
        if (roleId.HasValue && !await database.AccessRoles.AnyAsync(
                item => item.TenantId == tenantId && item.Id == roleId, cancellationToken).ConfigureAwait(false))
        {
            return RoleAccessWriteResult.InvalidRole;
        }

        int updated = await users.Where(item => item.Revision == expectedRevision)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.RoleId, roleId)
                .SetProperty(item => item.Revision, item => item.Revision + 1), cancellationToken).ConfigureAwait(false);
        return updated == 1 ? RoleAccessWriteResult.Saved : RoleAccessWriteResult.Conflict;
    }

    public async Task<RoleAccessWriteResult> SavePolicyAsync(
        string tenantId, AgentRolePolicy policy, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (!await database.AgentConfigurations.AnyAsync(item => item.TenantId == tenantId && item.AgentId == policy.AgentId,
                cancellationToken).ConfigureAwait(false))
        {
            return RoleAccessWriteResult.NotFound;
        }

        AgentRolePolicyEntity? current = await database.AgentRolePolicies.Include(item => item.Permissions)
            .SingleOrDefaultAsync(item => item.TenantId == tenantId && item.AgentId == policy.AgentId,
                cancellationToken).ConfigureAwait(false);
        if ((current?.Revision ?? 0) != policy.Revision)
        {
            return RoleAccessWriteResult.Conflict;
        }

        Guid[] roleIds = policy.Restricted ? policy.RoleIds.Distinct().ToArray() : [];
        if (roleIds.Length > 0 && await database.AccessRoles.CountAsync(
                item => item.TenantId == tenantId && roleIds.Contains(item.Id), cancellationToken).ConfigureAwait(false)
            != roleIds.Length)
        {
            return RoleAccessWriteResult.InvalidRole;
        }

        if (current is null)
        {
            current = new AgentRolePolicyEntity { TenantId = tenantId, AgentId = policy.AgentId };
            database.AgentRolePolicies.Add(current);
        }
        current.Restricted = policy.Restricted;
        current.Revision++;
        AgentRolePermissionEntity[] removed = current.Permissions.Where(item => !roleIds.Contains(item.RoleId)).ToArray();
        database.AgentRolePermissions.RemoveRange(removed);
        foreach (Guid added in roleIds.Except(current.Permissions.Select(item => item.RoleId)))
        {
            current.Permissions.Add(new AgentRolePermissionEntity
                { TenantId = tenantId, AgentId = policy.AgentId, RoleId = added });
        }

        try
        {
            await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return RoleAccessWriteResult.Saved;
        }
        catch (DbUpdateConcurrencyException)
        {
            return RoleAccessWriteResult.Conflict;
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException postgres
            && postgres.SqlState is PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ForeignKeyViolation)
        {
            return RoleAccessWriteResult.Conflict;
        }
    }

    public async Task<IReadOnlyList<string>> FindDeniedAgentsAsync(
        string tenantId, SsoIdentity? identity, string[] agentIds, CancellationToken cancellationToken = default)
    {
        if (agentIds.Length == 0)
        {
            return [];
        }
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        IQueryable<AgentRolePolicyEntity> restricted = database.AgentRolePolicies.AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.Restricted && agentIds.Contains(item.AgentId));
        if (identity is not null)
        {
            restricted = restricted.Where(item => !item.Permissions.Any(permission => database.SsoUserRoles.Any(user =>
                user.TenantId == tenantId && user.Issuer == identity.Issuer && user.Subject == identity.Subject
                && user.RoleId == permission.RoleId)));
        }
        return await restricted.Select(item => item.AgentId).ToListAsync(cancellationToken).ConfigureAwait(false);
    }
}
