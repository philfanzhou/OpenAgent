namespace OpenAgent.Framework.Entities;

internal sealed class AccessRoleEntity
{
    public required string TenantId { get; init; }
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required string NormalizedName { get; init; }
}
