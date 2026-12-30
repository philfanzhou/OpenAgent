using Microsoft.EntityFrameworkCore;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;
using OpenAgent.Framework.Entities;
using OpenAgent.Framework.Persistence;

namespace OpenAgent.Framework.Security;

/// <summary>
/// 第三方 API Key 的管理面存储。认证校验用 SHA256 哈希（与
/// <see cref="EfThirdPartyApiKeyIdentityResolver"/> 一致）；普通密钥另存一份按租户加密的明文副本，
/// 供管理页回看（内部平台需要能查看明文）。吊销为 IsEnabled=false（软删除，便于审计）。
/// 管理面按租户分页查询（每页最多 <see cref="MaxPageSize"/> 条，最多 <see cref="MaxPages"/> 页）；
/// 每租户最多 <see cref="MaxKeysPerTenant"/> 个 Key（100），超出拒绝创建。
/// </summary>
public interface IApiKeyManagementStore
{
    Task<ApiKeyPage> ListAsync(ApiKeyQuery query, CancellationToken ct);
    Task<(ApiKeyRecord Record, string PlainKey)> CreateAsync(ApiKeyRecordSpec spec, CancellationToken ct);
    /// <summary>回看明文 Key。渠道密钥和仅存摘要的旧记录返回 null。</summary>
    Task<string?> GetPlainKeyAsync(string tenant, string id, CancellationToken ct);
    Task<ApiKeyRecord?> SetEnabledAsync(string tenant, string id, bool enabled, CancellationToken ct);
    Task<bool> DeleteAsync(string tenant, string id, CancellationToken ct);
 }

/// <summary>一页结果：当前页记录 + 过滤后的总数，供前端算页数。</summary>
public sealed record ApiKeyPage(IReadOnlyList<ApiKeyRecord> Items, int Total);

/// <summary>列表筛选条件。字符串字段为包含匹配（忽略大小写）；状态与时间为区间。</summary>
public sealed record ApiKeyQuery(
    string? TenantId = null,
    string? Name = null,
    string? UserId = null,
    string? Scopes = null,
    bool? IsEnabled = null,
    DateTimeOffset? CreatedFrom = null,
    DateTimeOffset? CreatedTo = null,
    ExpiredFilter Expired = ExpiredFilter.Any,
    int Page = 1,
    int PageSize = EfApiKeyManagementStore.DefaultPageSize);

/// <summary>过期筛选：不限 / 永不过期 / 未过期（含永不过期）/ 已过期。</summary>
public enum ExpiredFilter { Any, Never, Active, Expired }

public sealed record ChannelKeyPolicy(string AgentId, string AllowedDomain, string Issuer);

public sealed record ApiKeyRecord(
    string ApiKeyId, string Name, string UserId, string TenantId, string? Username,
    string Scopes, string Roles, bool IsEnabled, DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt, ChannelKeyPolicy? Channel = null);

public sealed record ApiKeyRecordSpec(
    string Name, string TenantId, string? UserId, string? Username, string? Scopes,
    string? Roles, int? ExpiresInDays, ChannelKeyPolicy? Channel = null);

public sealed class EfApiKeyManagementStore(
    IDbContextFactory<OpenAgentDbContext> contexts,
    IAgentSecretResolver secrets) : IApiKeyManagementStore
{
    /// <summary>供 API Key 身份调用的默认权限：执行 Agent、调用模型。</summary>
    public const string DefaultScopes = "agent.execute model.invoke";

    /// <summary>分页上限：每页最多 10 条，最多 10 页 → 一个租户最多 100 个 Key。</summary>
    public const int DefaultPageSize = 10;
    public const int MaxPageSize = 10;
    public const int MaxPages = 10;
    public const int MaxKeysPerTenant = MaxPageSize * MaxPages;

    public async Task<ApiKeyPage> ListAsync(ApiKeyQuery query, CancellationToken ct)
    {
        await using OpenAgentDbContext db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        IQueryable<ThirdPartyApiKeyEntity> rows = db.ThirdPartyApiKeys.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(query.TenantId))
            rows = rows.Where(k => k.TenantId == query.TenantId);
        if (!string.IsNullOrWhiteSpace(query.Name))
        {
            string name = query.Name.Trim().ToLower();
            rows = rows.Where(k => k.Name.ToLower().Contains(name));
        }
        if (!string.IsNullOrWhiteSpace(query.UserId))
        {
            // 用户分不清 UserId（integration:随机串）和显示用户名；两者任一命中即可。
            string userId = query.UserId.Trim().ToLower();
            rows = rows.Where(k => k.UserId.ToLower().Contains(userId) || (k.Username != null && k.Username.ToLower().Contains(userId)));
        }
        if (!string.IsNullOrWhiteSpace(query.Scopes))
        {
            string scopes = query.Scopes.Trim().ToLower();
            rows = rows.Where(k => k.Scopes.ToLower().Contains(scopes));
        }
        if (query.IsEnabled is bool enabled)
            rows = rows.Where(k => k.IsEnabled == enabled);
        if (query.CreatedFrom is DateTimeOffset from)
            rows = rows.Where(k => k.CreatedAt >= from);
        if (query.CreatedTo is DateTimeOffset to)
            rows = rows.Where(k => k.CreatedAt <= to);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        rows = query.Expired switch
        {
            ExpiredFilter.Never => rows.Where(k => k.ExpiresAt == null),
            ExpiredFilter.Active => rows.Where(k => k.ExpiresAt == null || k.ExpiresAt > now),
            ExpiredFilter.Expired => rows.Where(k => k.ExpiresAt != null && k.ExpiresAt <= now),
            _ => rows
        };

        int total = await rows.CountAsync(ct).ConfigureAwait(false);
        int pageSize = Math.Clamp(query.PageSize, 1, MaxPageSize);
        int page = Math.Clamp(query.Page, 1, Math.Max(1, MaxPages));
        List<ThirdPartyApiKeyEntity> items = await rows
            .OrderByDescending(k => k.CreatedAt)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .ToListAsync(ct).ConfigureAwait(false);
        return new ApiKeyPage(items.Select(ToRecord).ToList(), total);
    }

    public async Task<(ApiKeyRecord, string)> CreateAsync(ApiKeyRecordSpec spec, CancellationToken ct)
    {
        await using OpenAgentDbContext countDb = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        int existing = await countDb.ThirdPartyApiKeys.CountAsync(k => k.TenantId == spec.TenantId, ct).ConfigureAwait(false);
        if (existing >= MaxKeysPerTenant)
            throw new InvalidOperationException(
                $"Tenant '{spec.TenantId}' already has {existing} API keys; the limit is {MaxKeysPerTenant}.");

        // 32 random bytes → base64url，加前缀便于识别与轮换。
        string plain = "oa_" + Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(plain)));
        // 明文副本按租户加密存储（"v1." 前缀，DataProtection），供管理页解密回看。
        // A channel key can assert employee identities. Only the creation response may contain it.
        string? encrypted = spec.Channel == null
            ? await secrets.ProtectAsync(spec.TenantId, plain, ct).ConfigureAwait(false) : null;
        var entity = new ThirdPartyApiKeyEntity
        {
            ApiKeyId = Guid.NewGuid().ToString("N"),
            Name = spec.Name.Trim(),
            KeyHash = hash,
            EncryptedKey = encrypted,
            ChannelAgent = spec.Channel?.AgentId,
            ChannelDomain = spec.Channel?.AllowedDomain,
            ChannelIssuer = spec.Channel?.Issuer,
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
        e.IsEnabled, e.CreatedAt, e.ExpiresAt,
        e.ChannelAgent != null && e.ChannelDomain != null && e.ChannelIssuer != null
            ? new ChannelKeyPolicy(e.ChannelAgent, e.ChannelDomain, e.ChannelIssuer) : null);
}
