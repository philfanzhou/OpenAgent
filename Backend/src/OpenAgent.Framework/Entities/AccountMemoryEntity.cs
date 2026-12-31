namespace OpenAgent.Framework.Entities;

internal sealed class AccountMemoryEntity
{
    public required string TenantId { get; init; }
    public required string UserId { get; init; }
    public required string Note { get; init; }
}
