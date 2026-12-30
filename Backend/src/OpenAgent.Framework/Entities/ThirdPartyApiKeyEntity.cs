namespace OpenAgent.Framework.Entities;

internal sealed class ThirdPartyApiKeyEntity
{
    public required string ApiKeyId { get; init; }
    public required string Name { get; init; }
    public required string KeyHash { get; init; }
    /// <summary>明文 Key 的租户级加密副本（IAgentSecretResolver，"v1." 前缀），供管理页回看；校验仍用 KeyHash。旧记录为 null。</summary>
    public string? EncryptedKey { get; init; }
    public required string UserId { get; init; }
    public required string TenantId { get; init; }
    public string? Username { get; init; }
    public string? Email { get; init; }
    public string? ChannelAgent { get; init; }
    public string? ChannelDomain { get; init; }
    public string? ChannelIssuer { get; init; }
    public string Scopes { get; init; } = string.Empty;
    public string Roles { get; init; } = string.Empty;
    public string Groups { get; init; } = string.Empty;
    public bool IsEnabled { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
}
