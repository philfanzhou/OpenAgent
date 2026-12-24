namespace OpenAgent.Framework.Entities;

internal sealed class AgentRolePermissionEntity
{
    public required string TenantId { get; init; }
    public required string AgentId { get; init; }
    public required Guid RoleId { get; init; }
}
