namespace OpenAgent.Framework.Entities;

internal sealed class SsoUserRoleEntity
{
    public required string TenantId { get; init; }
    public required Guid Id { get; init; }
    public required string Issuer { get; init; }
    public required string Subject { get; init; }
    public required string Username { get; init; }
    public string? Email { get; set; }
    // Email is retained for the directory even when the current login no longer verifies it.
    public bool ChannelEmailVerified { get; set; }
    public Guid? RoleId { get; set; }
    public long Revision { get; set; }
}
