using OpenAgent.Contracts.Security;

namespace OpenAgent.Engine.Host.Security;

internal sealed class RoleAccessOptions
{
    internal const string SectionName = "RoleAccess";

    public BootstrapRoleAdmin[] BootstrapAdmins { get; set; } = [];

    internal bool CanManage(IAgentUserContext user) =>
        user.IsAuthenticated && user.TenantId is { } tenantId && user.SsoIdentity is { } sso
        && BootstrapAdmins.Any(admin =>
            string.Equals(admin.TenantId, tenantId, StringComparison.Ordinal)
            && string.Equals(admin.Issuer, sso.Issuer, StringComparison.Ordinal)
            && string.Equals(admin.Subject, sso.Subject, StringComparison.Ordinal));

    internal bool HasValidBootstrapAdmins() => BootstrapAdmins is not null && BootstrapAdmins.All(admin =>
        admin?.TenantId is { Length: <= 256 } tenantId && !string.IsNullOrWhiteSpace(tenantId)
        && !tenantId.Contains('\0') && tenantId == tenantId.Trim()
        && RoleAccessIdentity.Create(admin.Issuer, admin.Subject) is not null);
}
