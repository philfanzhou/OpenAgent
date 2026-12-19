using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>
/// 进程内角色访问存储：只建模“被限制的 Agent”这一执行期会用到的规则，
/// 其余管理接口返回空结果（场景不覆盖管理面写入）。
/// </summary>
internal sealed class ScenarioRoleStore : IRoleAccessStore
{
    private readonly HashSet<(string TenantId, string Subject)> _restricted = [];

    /// <summary>按登录名限制 Agent；仅对该 SSO 主体拒绝执行。</summary>
    internal void Restrict(string tenantId, string subject, params string[] agentIds)
    {
        foreach (string agentId in agentIds)
        {
            _restricted.Add((tenantId, subject + "\0" + agentId));
        }
    }

    public Task<IReadOnlyList<string>> FindDeniedAgentsAsync(
        string tenantId, SsoIdentity? identity, string[] agentIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>(identity is null
            ? []
            : agentIds.Where(agentId => _restricted.Contains((tenantId, identity.Subject + "\0" + agentId))).ToArray());

    public Task<bool> RegisterSsoUserAsync(string tenantId, SsoIdentity identity, string username, string? email = null,
        CancellationToken cancellationToken = default) => Task.FromResult(false);

    public Task<bool> IsAdministratorAsync(string tenantId, SsoIdentity identity,
        CancellationToken cancellationToken = default) => Task.FromResult(false);

    public Task<UserRolePage> ListUsersAsync(string tenantId, string? search, Guid? roleId, bool unassigned, int skip,
        int take, CancellationToken cancellationToken = default) => Task.FromResult(new UserRolePage([], false));

    public Task<UserRoleSummary> SummarizeUsersAsync(string tenantId, CancellationToken cancellationToken = default) =>
        Task.FromResult(new UserRoleSummary(0, 0, 0, []));

    public Task<IReadOnlyList<AccessRole>> ListRolesAsync(string tenantId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AccessRole>>([]);

    public Task<IReadOnlyList<AgentRolePolicy>> ListPoliciesAsync(string tenantId,
        CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AgentRolePolicy>>([]);

    public Task<AccessRole?> CreateRoleAsync(string tenantId, string name, CancellationToken cancellationToken = default) =>
        Task.FromResult<AccessRole?>(null);

    public Task<RoleAccessWriteResult> SetUserRoleAsync(string tenantId, Guid userId, Guid? roleId, long expectedRevision,
        CancellationToken cancellationToken = default) => Task.FromResult(RoleAccessWriteResult.NotFound);

    public Task<RoleAccessWriteResult> CreateInvitationAsync(string tenantId, string login, Guid roleId,
        CancellationToken cancellationToken = default) => Task.FromResult(RoleAccessWriteResult.NotFound);

    public Task<RoleAccessWriteResult> SetInvitationRoleAsync(string tenantId, Guid invitationId, Guid roleId,
        CancellationToken cancellationToken = default) => Task.FromResult(RoleAccessWriteResult.NotFound);

    public Task<bool> DeleteInvitationAsync(string tenantId, Guid invitationId,
        CancellationToken cancellationToken = default) => Task.FromResult(false);

    public Task<RoleAccessWriteResult> SavePolicyAsync(string tenantId, AgentRolePolicy policy,
        CancellationToken cancellationToken = default) => Task.FromResult(RoleAccessWriteResult.Saved);
}
