namespace OpenAgent.Framework.Entities;

internal sealed class RoleAccessAdministratorEntity
{
    public required string TenantId { get; init; }
    public required Guid UserId { get; init; }
}
