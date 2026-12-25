namespace OpenAgent.Framework.Entities;

internal sealed class AgentRolePolicyEntity
{
    public required string TenantId { get; init; }
    public required string AgentId { get; init; }
    public bool Restricted { get; set; }
    public long Revision { get; set; }
    public List<AgentRolePermissionEntity> Permissions { get; } = [];
}
