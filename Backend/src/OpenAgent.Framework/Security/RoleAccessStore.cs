using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using OpenAgent.Contracts.Security;
using OpenAgent.Framework.Entities;

namespace OpenAgent.Framework.Security;

internal sealed class RoleAccessStore(IDbContextFactory<OpenAgentDbContext> contexts,
    string? initialUsername = null) : IRoleAccessStore, IChannelUserResolver
{
    // Composite key includes the tenant. Never promote an existing role by display name.
    private static Guid AdminId => AccessRole.AdminId;
    private readonly string _initialUsername = (initialUsername
        ?? Environment.GetEnvironmentVariable("OPENAGENT_INITIAL_ADMIN_USERNAME") ?? "").Trim();

    private static Task LockTenantAsync(OpenAgentDbContext database, string tenant, CancellationToken ct) =>
        database.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({tenant}, 1472))", ct);

    public async Task<string?> GetInitialAdministratorAsync(string tenantId, CancellationToken cancellationToken)
    {
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await (from admin in database.RoleAccessAdministrators
                      join account in database.SsoUserRoles on admin.UserId equals account.Id
                      where admin.TenantId == tenantId && account.TenantId == tenantId
                      select account.Username).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<AccessRole?> RegisterUserAsync(
        string tenantId, SsoIdentity identity, string username, string? email = null, string? displayName = null,
        CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using IDbContextTransaction transaction = await database.Database
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        bool eligible = _initialUsername.Length == 0
            || string.Equals(username, _initialUsername, StringComparison.Ordinal);
        // Profile-only values may label an account, but cannot claim a login-based invitation.
        bool hasLogin = !string.IsNullOrWhiteSpace(username);
        string label = hasLogin ? username : displayName ?? email ?? identity.Subject;
        // Repeated /me calls need no tenant-wide write lock when registration is already complete.
        string? login = hasLogin ? NormalizeLogin(username) : null;
        string? address = email == null ? null : NormalizeLogin(email);
        // /me supplies only verified email. A sparse login must revoke channel access
        // even when the directory retains the previous address for display.
        bool channelVerified = !string.IsNullOrWhiteSpace(email) && identity.Issuer != "urn:openagent:basic";
        bool unchanged = await database.SsoUserRoles.AnyAsync(account => account.TenantId == tenantId
            && account.Issuer == identity.Issuer && account.Subject == identity.Subject
            && account.Username == label && (email == null || account.Email == email)
            && account.ChannelEmailVerified == channelVerified
            && database.AccessRoles.Any(role => role.TenantId == tenantId && role.Id == AdminId)
            && !database.SsoUserInvitations.Any(item => item.TenantId == tenantId
                && (item.NormalizedLogin == login || item.NormalizedLogin == address)), cancellationToken).ConfigureAwait(false);
        if (unchanged)
        {
            var current = await GetAssignedRoleAsync(database, tenantId, identity, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return current;
        }
        await LockTenantAsync(database, tenantId, cancellationToken).ConfigureAwait(false);
        await database.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO openagent.sso_user_roles
                ("TenantId", "Id", "Issuer", "Subject", "Username", "Email", "ChannelEmailVerified", "Revision")
            VALUES ({tenantId}, {Guid.NewGuid()}, {identity.Issuer}, {identity.Subject}, {label}, {email}, {channelVerified}, 0)
            ON CONFLICT ("TenantId", "Issuer", "Subject") DO UPDATE
            SET "Username" = CASE
                    WHEN {hasLogin} OR sso_user_roles."Username" = sso_user_roles."Subject" THEN EXCLUDED."Username"
                    WHEN sso_user_roles."Username" = sso_user_roles."Email"
                        THEN COALESCE(EXCLUDED."Email", sso_user_roles."Username")
                    ELSE sso_user_roles."Username" END,
                "Email" = COALESCE(EXCLUDED."Email", sso_user_roles."Email"),
                "ChannelEmailVerified" = EXCLUDED."ChannelEmailVerified",
                "Revision" = sso_user_roles."Revision" + 1
            WHERE (({hasLogin} OR sso_user_roles."Username" = sso_user_roles."Subject")
                    AND sso_user_roles."Username" IS DISTINCT FROM EXCLUDED."Username")
                OR (EXCLUDED."Email" IS NOT NULL AND sso_user_roles."Email" IS DISTINCT FROM EXCLUDED."Email")
                OR sso_user_roles."ChannelEmailVerified" IS DISTINCT FROM EXCLUDED."ChannelEmailVerified"
            """, cancellationToken).ConfigureAwait(false);
        await ApplyInvitationAsync(database, tenantId, identity, username, email, cancellationToken).ConfigureAwait(false);
        if (!await database.AccessRoles.AnyAsync(role => role.TenantId == tenantId && role.Id == AdminId,
                cancellationToken).ConfigureAwait(false))
        {
            Guid? owner = await database.RoleAccessAdministrators.Where(admin => admin.TenantId == tenantId)
                .Select(admin => (Guid?)admin.UserId).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (owner != null || eligible)
            {
                if (owner == null)
                {
                    owner = await database.SsoUserRoles.Where(account => account.TenantId == tenantId
                            && account.Issuer == identity.Issuer && account.Subject == identity.Subject)
                        .Select(account => account.Id).SingleAsync(cancellationToken).ConfigureAwait(false);
                    database.RoleAccessAdministrators.Add(new() { TenantId = tenantId, UserId = owner.Value });
                }
                string name = "Admin";
                if (await database.AccessRoles.AnyAsync(role => role.TenantId == tenantId && role.NormalizedName == "ADMIN",
                        cancellationToken).ConfigureAwait(false))
                    name = $"Admin (system {Guid.NewGuid():N})";
                database.AccessRoles.Add(new() { TenantId = tenantId, Id = AdminId, Name = name, NormalizedName = name.ToUpperInvariant() });
                await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await database.SsoUserRoles.Where(account => account.TenantId == tenantId && account.Id == owner)
                    .ExecuteUpdateAsync(update => update.SetProperty(account => account.RoleId, AdminId)
                        .SetProperty(account => account.Revision, account => account.Revision + 1), cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        // Only the current assignment grants rights, including after an administrator handoff.
        AccessRole? assigned = await GetAssignedRoleAsync(database, tenantId, identity, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return assigned;
    }

    public async Task<ChannelUser?> ResolveAsync(
        string tenant, string issuer, string email, string agent, CancellationToken ct)
    {
        // Check ambiguity before filtering by issuer or role. Never pick the more privileged match.
        await using var database = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        string normalized = NormalizeLogin(email);
        var accounts = await database.SsoUserRoles.AsNoTracking()
            .Where(u => u.TenantId == tenant && u.Issuer != "urn:openagent:basic"
                && u.ChannelEmailVerified && u.Email != null && u.Email.Trim().ToUpper() == normalized)
            .Select(u => new SsoIdentity(u.Issuer, u.Subject))
            .Take(2).ToListAsync(ct).ConfigureAwait(false);
        if (accounts.Count != 1 || accounts[0].Issuer != issuer || string.IsNullOrWhiteSpace(accounts[0].Subject))
            return null;

        SsoIdentity identity = accounts[0];
        if ((await FindDeniedAgentsAsync(tenant, identity, [agent], ct).ConfigureAwait(false)).Count != 0)
            return null;
        var role = await GetAssignedRoleAsync(database, tenant, identity, ct).ConfigureAwait(false);
        return new ChannelUser(tenant, identity, role?.Name);
    }

    public async Task<ChannelUser?> ResolveLoginAsync(string username, CancellationToken ct)
    {
        // The platform API key carries only a login name. It is matched against every tenant so the
        // request lands in the user's own tenant; a login that exists in two tenants is never guessed.
        await using var database = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        string normalized = NormalizeLogin(username);
        var accounts = await database.SsoUserRoles.AsNoTracking()
            .Where(u => u.Issuer != "urn:openagent:basic" && u.Username.Trim().ToUpper() == normalized)
            .Select(u => new { u.TenantId, u.Issuer, u.Subject })
            .Take(2).ToListAsync(ct).ConfigureAwait(false);
        if (accounts.Count != 1 || string.IsNullOrWhiteSpace(accounts[0].Subject)) return null;

        var identity = new SsoIdentity(accounts[0].Issuer, accounts[0].Subject);
        var role = await GetAssignedRoleAsync(database, accounts[0].TenantId, identity, ct).ConfigureAwait(false);
        return new ChannelUser(accounts[0].TenantId, identity, role?.Name);
    }

    public async Task<AccessRole?> GetAssignedRoleAsync(
        string tenantId, SsoIdentity identity, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await GetAssignedRoleAsync(database, tenantId, identity, cancellationToken).ConfigureAwait(false);
    }

    private static Task<AccessRole?> GetAssignedRoleAsync(
        OpenAgentDbContext database, string tenantId, SsoIdentity identity, CancellationToken cancellationToken) =>
        (from account in database.SsoUserRoles
         join role in database.AccessRoles on account.RoleId equals role.Id
         where account.TenantId == tenantId && role.TenantId == tenantId
             && account.Issuer == identity.Issuer && account.Subject == identity.Subject
         select new AccessRole(role.Id, role.Name)).SingleOrDefaultAsync(cancellationToken);

    // Binds a pre-assignment whose login name or email address matches this sign-in.
    private static async Task ApplyInvitationAsync(
        OpenAgentDbContext database, string tenantId, SsoIdentity identity, string username, string? email,
        CancellationToken cancellationToken)
    {
        List<string> logins = [];
        // A username that looks like an address is not proof of ownership of that address.
        if (!string.IsNullOrWhiteSpace(username) && !username.Contains('@')) logins.Add(NormalizeLogin(username));
        if (email?.Contains('@') == true)
        {
            logins.Add(NormalizeLogin(email));
        }

        if (logins.Count == 0) return;
        // Consume both aliases atomically. The earliest match wins only when the account has
        // no explicit role. A later removal cannot reactivate an unconsumed second assignment.
        await database.Database.ExecuteSqlInterpolatedAsync($"""
            WITH consumed AS (
                DELETE FROM openagent.sso_user_invitations
                WHERE "TenantId" = {tenantId} AND "NormalizedLogin" = ANY({logins.ToArray()})
                RETURNING "RoleId", "CreatedAt", "Id"
            ), earliest AS (
                SELECT "RoleId" FROM consumed ORDER BY "CreatedAt", "Id" LIMIT 1
            )
            UPDATE openagent.sso_user_roles AS account
            SET "RoleId" = earliest."RoleId", "Revision" = account."Revision" + 1
            FROM earliest
            WHERE account."TenantId" = {tenantId} AND account."Issuer" = {identity.Issuer}
                AND account."Subject" = {identity.Subject} AND account."RoleId" IS NULL
            """, cancellationToken).ConfigureAwait(false);
    }

    private static IQueryable<SsoUserRoleEntity> MatchingAccounts(
        OpenAgentDbContext database, string tenantId, string normalized)
    {
        var accounts = database.SsoUserRoles.AsNoTracking().Where(account => account.TenantId == tenantId);
        // Username can be a fallback display label. These are candidates for review, never automatic grants.
        return accounts.Where(account => account.Username.Trim().ToUpper() == normalized
            || (account.Email != null && account.Email.Trim().ToUpper() == normalized));
    }

    public async Task<IReadOnlyList<UserRoleAssignment>> MatchUsersAsync(
        string tenantId, string login, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await MatchingAccounts(database, tenantId, NormalizeLogin(login))
            .Take(2)
            .Select(account => new UserRoleAssignment(account.Id, account.Username, account.Email, account.RoleId,
                account.Revision, false, account.Issuer, account.Subject))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<UserRolePage> ListUsersAsync(
        string tenantId, string? search, Guid? roleId, bool unassigned, int skip, int take,
        CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        IQueryable<SsoUserRoleEntity> accounts = database.SsoUserRoles.AsNoTracking().Where(item => item.TenantId == tenantId);
        IQueryable<SsoUserInvitationEntity> invitations = database.SsoUserInvitations.AsNoTracking()
            .Where(item => item.TenantId == tenantId);
        if (!string.IsNullOrWhiteSpace(search))
        {
            string escaped = search.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
            string pattern = $"%{escaped}%";
            accounts = accounts.Where(item => EF.Functions.ILike(item.Username, pattern, "\\")
                || EF.Functions.ILike(item.Subject, pattern, "\\") || EF.Functions.ILike(item.Email!, pattern, "\\"));
            invitations = invitations.Where(item => EF.Functions.ILike(item.Login, pattern, "\\"));
        }
        if (unassigned)
        {
            // A pre-assignment always carries a role, so none of them matches "no role".
            accounts = accounts.Where(item => item.RoleId == null);
            invitations = invitations.Where(item => false);
        }
        else if (roleId is { } filter)
        {
            accounts = accounts.Where(item => item.RoleId == filter);
            invitations = invitations.Where(item => item.RoleId == filter);
        }

        // Both sides project to the same anonymous shape so the union, ordering and paging run in SQL.
        var users = accounts.Select(item => new
        {
            item.Id, item.Username, item.Email, item.RoleId, item.Revision, Pending = false,
            Issuer = (string?)item.Issuer, Subject = (string?)item.Subject
        });
        var pending = invitations.Select(item => new
        {
            item.Id, Username = item.Login, Email = (string?)null, RoleId = (Guid?)item.RoleId, Revision = 0L,
            Pending = true, Issuer = (string?)null, Subject = (string?)null
        });
        List<UserRoleAssignment> page = await users.Concat(pending)
            .OrderBy(item => item.Username).ThenBy(item => item.Id)
            .Skip(skip).Take(take + 1)
            .Select(item => new UserRoleAssignment(
                item.Id, item.Username, item.Email, item.RoleId, item.Revision, item.Pending, item.Issuer, item.Subject))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        bool hasMore = page.Count > take;
        if (hasMore)
        {
            page.RemoveAt(take);
        }
        return new UserRolePage(page, hasMore);
    }

    public async Task<UserRoleSummary> SummarizeUsersAsync(
        string tenantId, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        List<RoleMemberCount> accounts = await database.SsoUserRoles.AsNoTracking().Where(item => item.TenantId == tenantId)
            .GroupBy(item => item.RoleId).Select(group => new RoleMemberCount(group.Key ?? Guid.Empty, group.Count()))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        List<RoleMemberCount> invitations = await database.SsoUserInvitations.AsNoTracking()
            .Where(item => item.TenantId == tenantId)
            .GroupBy(item => item.RoleId).Select(group => new RoleMemberCount(group.Key, group.Count()))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        // Guid.Empty stands for "no role"; pre-assignments always carry one.
        Dictionary<Guid, int> counts = [];
        foreach (RoleMemberCount count in accounts.Concat(invitations))
        {
            counts[count.RoleId] = counts.GetValueOrDefault(count.RoleId) + count.Count;
        }
        int unassigned = counts.GetValueOrDefault(Guid.Empty);
        counts.Remove(Guid.Empty);
        return new UserRoleSummary(unassigned + counts.Values.Sum(), unassigned, invitations.Sum(count => count.Count),
            [.. counts.Select(pair => new RoleMemberCount(pair.Key, pair.Value))]);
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

    public Task<RoleAccessWriteResult> SetUserRoleAsync(
        string tenantId, Guid userId, Guid? roleId, long expectedRevision, CancellationToken cancellationToken = default) =>
        WriteUserAsync(tenantId, userId, roleId, expectedRevision, delete: false, cancellationToken);

    public Task<RoleAccessWriteResult> DeleteUserAsync(
        string tenantId, Guid userId, long expectedRevision, CancellationToken cancellationToken = default) =>
        WriteUserAsync(tenantId, userId, null, expectedRevision, delete: true, cancellationToken);

    private async Task<RoleAccessWriteResult> WriteUserAsync(
        string tenantId, Guid userId, Guid? roleId, long expectedRevision, bool delete, CancellationToken cancellationToken)
    {
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockTenantAsync(database, tenantId, cancellationToken).ConfigureAwait(false);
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

        if (roleId != AdminId && await users.AnyAsync(item => item.RoleId == AdminId, cancellationToken).ConfigureAwait(false)
            && !await database.SsoUserRoles.AnyAsync(item => item.TenantId == tenantId && item.Id != userId
                && item.RoleId == AdminId, cancellationToken).ConfigureAwait(false))
            return RoleAccessWriteResult.LastAdministrator;

        users = users.Where(item => item.Revision == expectedRevision);
        int updated;
        if (delete)
        {
            // The initial owner is a historical reference. The built-in role survives an administrator handoff.
            await database.RoleAccessAdministrators.Where(item => item.TenantId == tenantId && item.UserId == userId)
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            updated = await users.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            updated = await users.ExecuteUpdateAsync(setters => setters.SetProperty(item => item.RoleId, roleId)
                    .SetProperty(item => item.Revision, item => item.Revision + 1), cancellationToken).ConfigureAwait(false);
        }
        if (updated != 1) return RoleAccessWriteResult.Conflict;
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return RoleAccessWriteResult.Saved;
    }

    public async Task<RoleAccessWriteResult> CreateInvitationAsync(
        string tenantId, string login, Guid roleId, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // Recheck inside the same lock as registration, including when an account signs in after the UI lookup.
        await LockTenantAsync(database, tenantId, cancellationToken).ConfigureAwait(false);
        if (!await database.AccessRoles.AnyAsync(
                item => item.TenantId == tenantId && item.Id == roleId, cancellationToken).ConfigureAwait(false))
        {
            return RoleAccessWriteResult.InvalidRole;
        }
        login = login.Trim();
        string normalized = NormalizeLogin(login);
        bool listed = await MatchingAccounts(database, tenantId, normalized).AnyAsync(cancellationToken)
            .ConfigureAwait(false)
            || await database.SsoUserInvitations.AnyAsync(
                item => item.TenantId == tenantId && item.NormalizedLogin == normalized, cancellationToken)
                .ConfigureAwait(false);
        if (listed)
        {
            return RoleAccessWriteResult.Conflict;
        }

        database.SsoUserInvitations.Add(new SsoUserInvitationEntity
        {
            TenantId = tenantId, Id = Guid.NewGuid(), Login = login, NormalizedLogin = normalized,
            RoleId = roleId, CreatedAt = DateTimeOffset.UtcNow
        });
        try
        {
            await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return RoleAccessWriteResult.Saved;
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return RoleAccessWriteResult.Conflict;
        }
    }

    public async Task<RoleAccessWriteResult> SetInvitationRoleAsync(
        string tenantId, Guid invitationId, Guid roleId, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        IQueryable<SsoUserInvitationEntity> invitations = database.SsoUserInvitations
            .Where(item => item.TenantId == tenantId && item.Id == invitationId);
        if (!await invitations.AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            return RoleAccessWriteResult.NotFound;
        }
        if (!await database.AccessRoles.AnyAsync(
                item => item.TenantId == tenantId && item.Id == roleId, cancellationToken).ConfigureAwait(false))
        {
            return RoleAccessWriteResult.InvalidRole;
        }

        int updated = await invitations.ExecuteUpdateAsync(
            setters => setters.SetProperty(item => item.RoleId, roleId), cancellationToken).ConfigureAwait(false);
        return updated == 1 ? RoleAccessWriteResult.Saved : RoleAccessWriteResult.NotFound;
    }

    public async Task<bool> DeleteInvitationAsync(
        string tenantId, Guid invitationId, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await database.SsoUserInvitations.Where(item => item.TenantId == tenantId && item.Id == invitationId)
            .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false) == 1;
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

    // Login names and email addresses are matched without regard to surrounding whitespace or case.
    private static string NormalizeLogin(string value) => value.Trim().ToUpperInvariant();
}
