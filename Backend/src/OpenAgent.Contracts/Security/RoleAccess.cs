using OpenAgent.Contracts.Configuration;

namespace OpenAgent.Contracts.Security;

public sealed record SsoIdentity(string Issuer, string Subject);

/// <summary>Existing account resolved for one channel request. Never registers a user or claims an invitation.</summary>
public sealed record ChannelUser(string TenantId, SsoIdentity Identity, string? Role);

public interface IChannelUserResolver
{
    Task<ChannelUser?> ResolveAsync(string tenant, string issuer, string email, string agent, CancellationToken ct);

    /// <summary>
    /// Resolves the platform-wide API key request sent on behalf of an SSO login name. The login
    /// identifies the user across every tenant; null when unknown or ambiguous. Never registers a user.
    /// </summary>
    Task<ChannelUser?> ResolveLoginAsync(string username, CancellationToken ct);
}

public sealed record AccessRole(Guid Id, string Name)
{
    public static readonly Guid AdminId = new("e67c0425-a5df-42aa-af58-4c02cf872dc1");
    public bool IsAdministrator => Id == AdminId;
}

/// <summary>A signed-in SSO user, or a pre-assignment waiting for its first login when <see cref="Pending"/> is set.</summary>
public sealed record UserRoleAssignment(
    Guid Id, string Username, string? Email, Guid? RoleId, long Revision, bool Pending, string? Issuer, string? Subject);

public sealed record UserRolePage(IReadOnlyList<UserRoleAssignment> Users, bool HasMore);

public sealed record RoleMemberCount(Guid RoleId, int Count);

public sealed record UserRoleSummary(int Total, int Unassigned, int Pending, IReadOnlyList<RoleMemberCount> Roles);

public sealed record AgentRolePolicy(string AgentId, bool Restricted, IReadOnlyList<Guid> RoleIds, long Revision);

public sealed record RoleAccessConfiguration(
    IReadOnlyList<AccessRole> Roles,
    IReadOnlyList<AgentSummary> Agents,
    IReadOnlyList<AgentRolePolicy> Policies);

public enum RoleAccessWriteResult
{
    Saved,
    InvalidRole,
    NotFound,
    Conflict,
    LastAdministrator
}

public interface IRoleAccessStore
{
    Task<string?> GetInitialAdministratorAsync(string tenantId, CancellationToken cancellationToken) =>
        Task.FromResult<string?>(null);

    /// <summary>Registers a verified login and returns its current platform role in the same transaction.</summary>
    /// <remarks>Only username and verified email may match assignments. Display name is for presentation only.</remarks>
    Task<AccessRole?> RegisterUserAsync(string tenantId, SsoIdentity identity, string username,
        string? email = null, string? displayName = null, CancellationToken cancellationToken = default);

    Task<AccessRole?> GetAssignedRoleAsync(string tenantId, SsoIdentity identity,
        CancellationToken cancellationToken = default);

    /// <summary>Lists signed-in users and pending pre-assignments together, ordered by username.</summary>
    Task<UserRolePage> ListUsersAsync(string tenantId, string? search, Guid? roleId, bool unassigned, int skip,
        int take, CancellationToken cancellationToken = default);

    /// <summary>Up to two signed-in candidates for explicit assignment by id. A profile label alone cannot grant a role.</summary>
    Task<IReadOnlyList<UserRoleAssignment>> MatchUsersAsync(string tenantId, string login,
        CancellationToken cancellationToken = default);

    Task<UserRoleSummary> SummarizeUsersAsync(string tenantId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AccessRole>> ListRolesAsync(string tenantId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentRolePolicy>> ListPoliciesAsync(string tenantId,
        CancellationToken cancellationToken = default);

    Task<AccessRole?> CreateRoleAsync(string tenantId, string name, CancellationToken cancellationToken = default);

    Task<RoleAccessWriteResult> SetUserRoleAsync(string tenantId, Guid userId, Guid? roleId, long expectedRevision,
        CancellationToken cancellationToken = default);

    Task<RoleAccessWriteResult> DeleteUserAsync(string tenantId, Guid userId, long expectedRevision,
        CancellationToken cancellationToken = default);

    /// <summary>Pre-assigns a role to a login that has not signed in yet; Conflict when the login is already listed.</summary>
    Task<RoleAccessWriteResult> CreateInvitationAsync(string tenantId, string login, Guid roleId,
        CancellationToken cancellationToken = default);

    Task<RoleAccessWriteResult> SetInvitationRoleAsync(string tenantId, Guid invitationId, Guid roleId,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteInvitationAsync(string tenantId, Guid invitationId,
        CancellationToken cancellationToken = default);

    Task<RoleAccessWriteResult> SavePolicyAsync(string tenantId, AgentRolePolicy policy,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> FindDeniedAgentsAsync(
        string tenantId, SsoIdentity? identity, string[] agentIds, CancellationToken cancellationToken = default);
}
