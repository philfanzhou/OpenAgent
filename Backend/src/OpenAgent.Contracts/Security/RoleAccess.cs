using OpenAgent.Contracts.Configuration;

namespace OpenAgent.Contracts.Security;

public sealed record SsoIdentity(string Issuer, string Subject);

public sealed record AccessRole(Guid Id, string Name);

public sealed record UserRoleAssignment(
    Guid Id, string Issuer, string Subject, string Username, Guid? RoleId, long Revision);

public sealed record UserRolePage(IReadOnlyList<UserRoleAssignment> Users, bool HasMore);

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
    Conflict
}

public interface IRoleAccessStore
{
    /// <summary>Registers the SSO user and returns whether they are the tenant's role administrator.</summary>
    Task<bool> RegisterSsoUserAsync(string tenantId, SsoIdentity identity, string username,
        CancellationToken cancellationToken = default);

    Task<bool> IsAdministratorAsync(string tenantId, SsoIdentity identity,
        CancellationToken cancellationToken = default);

    Task<UserRolePage> ListUsersAsync(string tenantId, string? search, int skip, int take,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AccessRole>> ListRolesAsync(string tenantId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentRolePolicy>> ListPoliciesAsync(string tenantId,
        CancellationToken cancellationToken = default);

    Task<AccessRole?> CreateRoleAsync(string tenantId, string name, CancellationToken cancellationToken = default);

    Task<RoleAccessWriteResult> SetUserRoleAsync(string tenantId, Guid userId, Guid? roleId, long expectedRevision,
        CancellationToken cancellationToken = default);

    Task<RoleAccessWriteResult> SavePolicyAsync(string tenantId, AgentRolePolicy policy,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> FindDeniedAgentsAsync(
        string tenantId, SsoIdentity? identity, string[] agentIds, CancellationToken cancellationToken = default);
}
