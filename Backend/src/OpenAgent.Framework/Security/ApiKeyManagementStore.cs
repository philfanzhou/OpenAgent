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
/// </summary>
public interface IApiKeyManagementStore
{
    Task<IReadOnlyList<ApiKeyRecord>> ListAsync(string? tenantId, CancellationToken ct);
    Task<(ApiKeyRecord Record, string PlainKey)> CreateAsync(ApiKeyRecordSpec spec, CancellationToken ct);
    /// <summary>回看明文 Key。旧记录（加列前创建）没有密文，返回 null。</summary>
    Task<string?> GetPlainKeyAsync(string id, CancellationToken ct);
    Task<ApiKeyRecord?> SetEnabledAsync(string id, bool enabled, CancellationToken ct);
    Task<bool> DeleteAsync(string id, CancellationToken ct);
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

    public async Task<IReadOnlyList<ApiKeyRecord>> ListAsync(string? tenantId, CancellationToken ct)
    {
        await using OpenAgentDbContext db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        IQueryable<ThirdPartyApiKeyEntity> query = db.ThirdPartyApiKeys.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(tenantId))
            query = query.Where(k => k.TenantId == tenantId);
        List<ThirdPartyApiKeyEntity> rows = await query.OrderByDescending(k => k.CreatedAt).ToListAsync(ct).ConfigureAwait(false);
        return rows.Select(ToRecord).ToList();
    }

    public async Task<(ApiKeyRecord, string)> CreateAsync(ApiKeyRecordSpec spec, CancellationToken ct)
    {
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

    public async Task<string?> GetPlainKeyAsync(string id, CancellationToken ct)
    {
        await using OpenAgentDbContext db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        ThirdPartyApiKeyEntity? e = await db.ThirdPartyApiKeys.AsNoTracking().FirstOrDefaultAsync(k => k.ApiKeyId == id, ct).ConfigureAwait(false);
        if (e?.EncryptedKey is null) return null;
        return await secrets.ResolveAsync(e.TenantId, e.EncryptedKey, ct).ConfigureAwait(false);
    }

    public async Task<ApiKeyRecord?> SetEnabledAsync(string id, bool enabled, CancellationToken ct)
    {
        await using OpenAgentDbContext db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        ThirdPartyApiKeyEntity? e = await db.ThirdPartyApiKeys.FindAsync([id], ct).ConfigureAwait(false);
        if (e == null) return null;
        e.IsEnabled = enabled;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return ToRecord(e);
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken ct)
    {
        await using OpenAgentDbContext db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        ThirdPartyApiKeyEntity? e = await db.ThirdPartyApiKeys.FindAsync([id], ct).ConfigureAwait(false);
        if (e == null) return false;
        db.ThirdPartyApiKeys.Remove(e);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    private static ApiKeyRecord ToRecord(ThirdPartyApiKeyEntity e) => new(
        e.ApiKeyId, e.Name, e.UserId, e.TenantId, e.Username, e.Scopes, e.Roles,
        e.IsEnabled, e.CreatedAt, e.ExpiresAt);
}
