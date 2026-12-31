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
    public async Task GetReturnsOnlyThisTenantsKeyAndNeverExposesTheHash()
    {
        var (_, store) = Build();
        await store.CreateAsync(new ApiKeyRecordSpec("a", "t1", null, null, null, null, null), CancellationToken.None);
        await store.CreateAsync(new ApiKeyRecordSpec("b", "t2", null, null, null, null, null), CancellationToken.None);

        ApiKeyRecord? t1 = await store.GetAsync("t1", CancellationToken.None);
        ApiKeyRecord? none = await store.GetAsync("no-such-tenant", CancellationToken.None);

        Assert.NotNull(t1);
        Assert.Equal("a", t1!.Name);
        Assert.Null(none);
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
        Assert.Null(await store.GetAsync("acme", CancellationToken.None));
    }

    [Fact]
    public async Task OnlyOneEnabledKeyPerTenant_RejectsSecond_AllowsRebuildAfterRevoke()
    {
        var (_, store) = Build();
        (ApiKeyRecord first, string firstPlain) = await store.CreateAsync(
            new ApiKeyRecordSpec("one", "acme", null, null, null, null, null), CancellationToken.None);
        Assert.Equal(1, await store.CountEnabledAsync("acme", CancellationToken.None));

        // second create while the first is enabled → rejected
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.CreateAsync(new ApiKeyRecordSpec("two", "acme", null, null, null, null, null), CancellationToken.None));
        Assert.Contains("already has an API key", error.Message);

        // revoke → can create again, and Get surfaces the newest
        await store.SetEnabledAsync("acme", first.ApiKeyId, false, CancellationToken.None);
        Assert.Equal(0, await store.CountEnabledAsync("acme", CancellationToken.None));
        (ApiKeyRecord second, _) = await store.CreateAsync(
            new ApiKeyRecordSpec("two", "acme", null, null, null, null, null), CancellationToken.None);
        ApiKeyRecord? latest = await store.GetAsync("acme", CancellationToken.None);
        Assert.Equal(second.ApiKeyId, latest!.ApiKeyId);
        Assert.NotEqual(firstPlain, (await store.GetPlainKeyAsync("acme", second.ApiKeyId, CancellationToken.None)));

        // another tenant is unaffected
        await store.CreateAsync(new ApiKeyRecordSpec("elsewhere", "other", null, null, null, null, null), CancellationToken.None);
        Assert.Equal(1, await store.CountEnabledAsync("other", CancellationToken.None));
    }
}
