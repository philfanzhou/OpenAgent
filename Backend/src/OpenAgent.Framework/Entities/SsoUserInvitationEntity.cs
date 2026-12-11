namespace OpenAgent.Framework.Entities;

/// <summary>A role pre-assigned to a login name or email address before its first sign-in.</summary>
internal sealed class SsoUserInvitationEntity
{
    public required string TenantId { get; init; }
    public required Guid Id { get; init; }
    public required string Login { get; init; }
    public required string NormalizedLogin { get; init; }
    public required Guid RoleId { get; set; }
    public required DateTimeOffset CreatedAt { get; init; }
}
