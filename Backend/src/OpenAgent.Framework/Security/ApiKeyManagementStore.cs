using Microsoft.EntityFrameworkCore;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;
using OpenAgent.Framework.Entities;
using OpenAgent.Framework.Persistence;

namespace OpenAgent.Framework.Security;

/// <summary>
/// 第三方 API Key 的管理面存储。认证校验用 SHA256 哈希（与
/// <see cref="EfThirdPartyApiKeyIdentityResolver"/> 一致）；另存一份按租户加密的明文副本，
/// 供管理页回看（内部平台需要能查看明文）。吊销为 IsEnabled=false（软删除，便于审计）。
/// 每租户只保留一个 Key：已有启用中的 Key 时拒绝再创建，吊销后可重建。
/// </summary>
public interface IApiKeyManagementStore
{
    /// <summary>本租户的 Key（按创建时间取最新一个）；没有则返回 null。</summary>
    Task<ApiKeyRecord?> GetAsync(string tenant, CancellationToken ct);
    /// <summary>本租户当前启用中的 Key 数量（0 或 1），用于判断能否新建。</summary>
    Task<int> CountEnabledAsync(string tenant, CancellationToken ct);
    Task<(ApiKeyRecord Record, string PlainKey)> CreateAsync(ApiKeyRecordSpec spec, CancellationToken ct);
    /// <summary>回看明文 Key。仅存摘要的旧记录返回 null。</summary>
    Task<string?> GetPlainKeyAsync(string tenant, string id, CancellationToken ct);
    Task<ApiKeyRecord?> SetEnabledAsync(string tenant, string id, bool enabled, CancellationToken ct);
    Task<bool> DeleteAsync(string tenant, string id, CancellationToken ct);
}

public sealed record ApiKeyRecord(
    string ApiKeyId, string Name, string UserId, string TenantId, string? Username,
    string Scopes, string Roles, bool IsEnabled, DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt);

public sealed record ApiKeyRecordSpec(
    string Name, string TenantId, string? UserId, string? Username, string? Scopes,
    string? Roles, int? ExpiresInDays);

public sealed class EfApiKeyManagementStore(
    IDbContextFactory<OpenAgentDbContext> contexts,
    IAgentSecretResolver secrets) : IApiKeyManagementStore
{
    /// <summary>供 API Key 身份调用的默认权限：执行 Agent、调用模型。</summary>
    public const string DefaultScopes = "agent.execute model.invoke";

    public async Task<ApiKeyRecord?> GetAsync(string tenant, CancellationToken ct)
    {
        await using OpenAgentDbContext db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        ThirdPartyApiKeyEntity? e = await db.ThirdPartyApiKeys.AsNoTracking()
            .Where(k => k.TenantId == tenant)
            .OrderByDescending(k => k.CreatedAt)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return e is null ? null : ToRecord(e);
    }

    public async Task<int> CountEnabledAsync(string tenant, CancellationToken ct)
    {
        await using OpenAgentDbContext db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.ThirdPartyApiKeys.CountAsync(k => k.TenantId == tenant && k.IsEnabled, ct).ConfigureAwait(false);
    }

    public async Task<(ApiKeyRecord, string)> CreateAsync(ApiKeyRecordSpec spec, CancellationToken ct)
    {
        // 单 Key 模式：已有一个启用中的 Key 时拒绝再创建；吊销后可重建。
        int enabled = await CountEnabledAsync(spec.TenantId, ct).ConfigureAwait(false);
        if (enabled >= 1)
            throw new InvalidOperationException(
                $"Tenant '{spec.TenantId}' already has an API key; revoke it before creating a new one.");

        // 32 random bytes → base64url，加前缀便于识别与轮换。
        string plain = "oa_" + Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(plain)));
        // 明文副本按租户加密存储（"v1." 前缀，DataProtection），供管理页解密回看。
        string encrypted = await secrets.ProtectAsync(spec.TenantId, plain, ct).ConfigureAwait(false);
        var entity = new ThirdPartyApiKeyEntity
        {
            ApiKeyId = Guid.NewGuid().ToString("N"),
            Name = spec.Name.Trim(),
            KeyHash = hash,
            EncryptedKey = encrypted,
            UserId = string.IsNullOrWhiteSpace(spec.UserId) ? $"integration:{Guid.NewGuid():N}" : spec.UserId.Trim(),
            TenantId = spec.TenantId,
            Username = string.IsNullOrWhiteSpace(spec.Username) ? null : spec.Username.Trim(),
            Scopes = string.IsNullOrWhiteSpace(spec.Scopes) ? DefaultScopes : spec.Scopes.Trim(),
            Roles = string.IsNullOrWhiteSpace(spec.Roles) ? string.Empty : spec.Roles.Trim(),
            IsEnabled = true,
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = spec.ExpiresInDays is > 0 ? DateTimeOffset.UtcNow.AddDays(spec.ExpiresInDays.Value) : null
        };
        await using OpenAgentDbContext db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.ThirdPartyApiKeys.Add(entity);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return (ToRecord(entity), plain);
    }

    public async Task<string?> GetPlainKeyAsync(string tenant, string id, CancellationToken ct)
    {
        await using OpenAgentDbContext db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        ThirdPartyApiKeyEntity? e = await db.ThirdPartyApiKeys.AsNoTracking()
            .SingleOrDefaultAsync(k => k.TenantId == tenant && k.ApiKeyId == id, ct).ConfigureAwait(false);
        if (e?.EncryptedKey is null) return null;
        return await secrets.ResolveAsync(e.TenantId, e.EncryptedKey, ct).ConfigureAwait(false);
    }

    public async Task<ApiKeyRecord?> SetEnabledAsync(string tenant, string id, bool enabled, CancellationToken ct)
    {
        await using OpenAgentDbContext db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        ThirdPartyApiKeyEntity? e = await db.ThirdPartyApiKeys
            .SingleOrDefaultAsync(k => k.TenantId == tenant && k.ApiKeyId == id, ct).ConfigureAwait(false);
        if (e == null) return null;
        e.IsEnabled = enabled;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return ToRecord(e);
    }

    public async Task<bool> DeleteAsync(string tenant, string id, CancellationToken ct)
    {
        await using OpenAgentDbContext db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        ThirdPartyApiKeyEntity? e = await db.ThirdPartyApiKeys
            .SingleOrDefaultAsync(k => k.TenantId == tenant && k.ApiKeyId == id, ct).ConfigureAwait(false);
        if (e == null) return false;
        db.ThirdPartyApiKeys.Remove(e);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    private static ApiKeyRecord ToRecord(ThirdPartyApiKeyEntity e) => new(
        e.ApiKeyId, e.Name, e.UserId, e.TenantId, e.Username, e.Scopes, e.Roles,
        e.IsEnabled, e.CreatedAt, e.ExpiresAt);
}
