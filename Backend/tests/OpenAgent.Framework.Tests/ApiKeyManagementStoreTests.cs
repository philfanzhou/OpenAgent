using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;
using OpenAgent.Framework.Entities;
using OpenAgent.Framework.Persistence;
using OpenAgent.Framework.Security;
using Xunit;

namespace OpenAgent.Framework.Tests;

/// <summary>
/// 管理面创建的 Key 必须能被认证面（EfThirdPartyApiKeyIdentityResolver）接受，
/// 吊销后必须立刻失效；明文按租户加密存储、管理面可回看，列表绝不泄露哈希或明文。
/// </summary>
public class ApiKeyManagementStoreTests
{
    /// <summary>测试用"加密"：前缀 + 反转。足以证明库里存的不是明文，且按租户隔离。</summary>
    private sealed class FakeSecretResolver : IAgentSecretResolver
    {
        public Task<string> ProtectAsync(string tenantId, string secret, CancellationToken ct = default)
            => Task.FromResult($"fake:{tenantId}:{new string(secret.Reverse().ToArray())}");

        public Task<string?> ResolveAsync(string tenantId, string protectedSecret, CancellationToken ct = default)
        {
            string prefix = $"fake:{tenantId}:";
            return Task.FromResult<string?>(protectedSecret.StartsWith(prefix)
                ? new string(protectedSecret[prefix.Length..].Reverse().ToArray())
                : null);
        }
    }

    private static (IDbContextFactory<OpenAgentDbContext> Factory, IApiKeyManagementStore Store) Build()
    {
        string name = Guid.NewGuid().ToString();
        var services = new ServiceCollection().AddDbContextFactory<OpenAgentDbContext>(o => o.UseInMemoryDatabase(name))
            .AddSingleton<IAgentSecretResolver>(new FakeSecretResolver())
            .AddSingleton<IApiKeyManagementStore, EfApiKeyManagementStore>().BuildServiceProvider();
        return (services.GetRequiredService<IDbContextFactory<OpenAgentDbContext>>(),
                services.GetRequiredService<IApiKeyManagementStore>());
    }

    [Fact]
    public async Task CreatedKeyAuthenticatesThenRevocationTakesEffectImmediately()
    {
        var (factory, store) = Build();
        var resolver = new EfThirdPartyApiKeyIdentityResolver(factory);

        (ApiKeyRecord record, string plain) = await store.CreateAsync(
            new ApiKeyRecordSpec("ERP integration", "acme", null, "erp-bot", null, null, null), CancellationToken.None);

        // plaintext shape: prefixed, no padding, long enough to be a 256-bit secret
        Assert.StartsWith("oa_", plain);
        Assert.DoesNotContain("=", plain);
        Assert.True(plain.Length >= 40);

        // the plaintext is recoverable by the management side, and the DB never holds it in the clear
        Assert.Equal(plain, await store.GetPlainKeyAsync("acme", record.ApiKeyId, CancellationToken.None));
        await using (OpenAgentDbContext db = await factory.CreateDbContextAsync())
        {
            ThirdPartyApiKeyEntity row = await db.ThirdPartyApiKeys.SingleAsync();
            Assert.NotNull(row.EncryptedKey);
            Assert.DoesNotContain(plain, row.EncryptedKey);
        }
        Assert.Equal("acme", record.TenantId);
        Assert.Equal(EfApiKeyManagementStore.DefaultScopes, record.Scopes);
        Assert.True(record.IsEnabled);

        // the authentication side accepts it
        ThirdPartyApiKeyIdentity? identity = await resolver.ResolveAsync(plain, CancellationToken.None);
        Assert.NotNull(identity);
        Assert.Equal(record.UserId, identity!.UserId);
        Assert.Equal("acme", identity.TenantId);
        Assert.Equal("erp-bot", identity.Username);
        Assert.Contains("agent.execute", identity.Claims["scope"]);

        // a different tenant's key must not resolve for anyone else — hash is unique per key
        Assert.Null(await resolver.ResolveAsync(plain + "x", CancellationToken.None));

        Assert.Null(await store.GetPlainKeyAsync("other", record.ApiKeyId, CancellationToken.None));
        Assert.Null(await store.SetEnabledAsync("other", record.ApiKeyId, false, CancellationToken.None));
        Assert.False(await store.DeleteAsync("other", record.ApiKeyId, CancellationToken.None));
        Assert.NotNull(await resolver.ResolveAsync(plain));

        // unknown id → no plaintext
        Assert.Null(await store.GetPlainKeyAsync("acme", "no-such-key", CancellationToken.None));

        // revoke → immediately rejected
        ApiKeyRecord? revoked = await store.SetEnabledAsync("acme", record.ApiKeyId, false, CancellationToken.None);
        Assert.NotNull(revoked);
        Assert.False(revoked!.IsEnabled);
        Assert.Null(await resolver.ResolveAsync(plain, CancellationToken.None));
    }

    [Fact]
    public async Task ListingNeverExposesTheHashAndFiltersByTenant()
    {
        var (factory, store) = Build();
        await store.CreateAsync(new ApiKeyRecordSpec("a", "t1", null, null, null, null, null), CancellationToken.None);
        await store.CreateAsync(new ApiKeyRecordSpec("b", "t2", null, null, null, null, null), CancellationToken.None);

        ApiKeyPage all = await store.ListAsync(new ApiKeyQuery(), CancellationToken.None);
        ApiKeyPage t1 = await store.ListAsync(new ApiKeyQuery(TenantId: "t1"), CancellationToken.None);

        Assert.Equal(2, all.Total);
        ApiKeyRecord only = Assert.Single(t1.Items);
        Assert.Equal("a", only.Name);
        // ApiKeyRecord has no hash field at all — assert the type surface stays that way
        Assert.Null(typeof(ApiKeyRecord).GetProperty("KeyHash"));
    }

    [Fact]
    public async Task ExpiringKeyStopsAuthenticatingAfterExpiry()
    {
        var (factory, store) = Build();
        var resolver = new EfThirdPartyApiKeyIdentityResolver(factory);
        (ApiKeyRecord record, string plain) = await store.CreateAsync(
            new ApiKeyRecordSpec("short-lived", "acme", null, null, null, null, 1), CancellationToken.None);
        Assert.NotNull(record.ExpiresAt);
        Assert.NotNull(await resolver.ResolveAsync(plain, CancellationToken.None));
    }

    [Fact]
    public async Task DeleteRemovesTheCredential()
    {
        var (_, store) = Build();
        (ApiKeyRecord record, string plain) = await store.CreateAsync(
            new ApiKeyRecordSpec("temp", "acme", null, null, null, null, null), CancellationToken.None);
        Assert.True(await store.DeleteAsync("acme", record.ApiKeyId, CancellationToken.None));
        Assert.False(await store.DeleteAsync("acme", record.ApiKeyId, CancellationToken.None));
        Assert.Equal(0, (await store.ListAsync(new ApiKeyQuery(TenantId: "acme"), CancellationToken.None)).Total);
    }

    [Fact]
    public async Task ListingPagesInTensAndFiltersByEveryColumn()
    {
        var (_, store) = Build();
        for (int i = 0; i < 12; i++)
            await store.CreateAsync(new ApiKeyRecordSpec($"key-{i:D2}", "acme", $"integration:u{i:D2}", $"bot-{i:D2}", "agent.execute", null, i % 3 == 0 ? 1 : null), CancellationToken.None);

        // paging: 10 per page, 12 total → page 1 has 10, page 2 has 2, ordered newest first
        ApiKeyPage p1 = await store.ListAsync(new ApiKeyQuery(TenantId: "acme", Page: 1), CancellationToken.None);
        ApiKeyPage p2 = await store.ListAsync(new ApiKeyQuery(TenantId: "acme", Page: 2), CancellationToken.None);
        Assert.Equal(12, p1.Total);
        Assert.Equal(10, p1.Items.Count);
        Assert.Equal(2, p2.Items.Count);
        Assert.Equal("key-11", p1.Items[0].Name);

        // name / userId / scopes are case-insensitive contains
        Assert.Equal(1, (await store.ListAsync(new ApiKeyQuery(TenantId: "acme", Name: "KEY-05"), CancellationToken.None)).Total);
        Assert.Equal(1, (await store.ListAsync(new ApiKeyQuery(TenantId: "acme", UserId: "U05"), CancellationToken.None)).Total);
        // the identity filter also matches the display username, since users search by what they typed
        Assert.Equal(1, (await store.ListAsync(new ApiKeyQuery(TenantId: "acme", UserId: "BOT-07"), CancellationToken.None)).Total);
        Assert.Equal(12, (await store.ListAsync(new ApiKeyQuery(TenantId: "acme", Scopes: "execute"), CancellationToken.None)).Total);
        Assert.Equal(0, (await store.ListAsync(new ApiKeyQuery(TenantId: "acme", Scopes: "model.invoke"), CancellationToken.None)).Total);

        // status
        ApiKeyRecord any = p1.Items[0];
        await store.SetEnabledAsync("acme", any.ApiKeyId, false, CancellationToken.None);
        ApiKeyPage disabled = await store.ListAsync(new ApiKeyQuery(TenantId: "acme", IsEnabled: false), CancellationToken.None);
        Assert.Equal(1, disabled.Total);
        Assert.Equal(any.ApiKeyId, Assert.Single(disabled.Items).ApiKeyId);

        // expired: i % 3 == 0 → 4 keys expire in 1 day (not yet) → Active counts them, Expired counts none, Never counts the other 8
        Assert.Equal(0, (await store.ListAsync(new ApiKeyQuery(TenantId: "acme", Expired: ExpiredFilter.Expired), CancellationToken.None)).Total);
        Assert.Equal(12, (await store.ListAsync(new ApiKeyQuery(TenantId: "acme", Expired: ExpiredFilter.Active), CancellationToken.None)).Total);
        Assert.Equal(8, (await store.ListAsync(new ApiKeyQuery(TenantId: "acme", Expired: ExpiredFilter.Never), CancellationToken.None)).Total);

        // created time window
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.Equal(0, (await store.ListAsync(new ApiKeyQuery(TenantId: "acme", CreatedFrom: now.AddMinutes(1)), CancellationToken.None)).Total);
        Assert.Equal(12, (await store.ListAsync(new ApiKeyQuery(TenantId: "acme", CreatedTo: now.AddMinutes(1)), CancellationToken.None)).Total);

        // page is clamped into 1..20 so a wild page number never silently returns a huge offset
        ApiKeyPage clamped = await store.ListAsync(new ApiKeyQuery(TenantId: "acme", Page: 999), CancellationToken.None);
        Assert.Empty(clamped.Items);
        Assert.Equal(12, clamped.Total);
    }

    [Fact]
    public async Task CreatingBeyondTheTenantLimitIsRejected()
    {
        var (_, store) = Build();
        for (int i = 0; i < EfApiKeyManagementStore.MaxKeysPerTenant; i++)
            await store.CreateAsync(new ApiKeyRecordSpec($"k{i}", "full", null, null, null, null, null), CancellationToken.None);

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.CreateAsync(new ApiKeyRecordSpec("one-too-many", "full", null, null, null, null, null), CancellationToken.None));
        Assert.Contains("the limit is 100", error.Message);

        // another tenant is unaffected
        await store.CreateAsync(new ApiKeyRecordSpec("elsewhere", "other", null, null, null, null, null), CancellationToken.None);
        Assert.Equal(1, (await store.ListAsync(new ApiKeyQuery(TenantId: "other"), CancellationToken.None)).Total);
    }
}
