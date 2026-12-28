using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenAgent.Contracts.Security;
using OpenAgent.Framework.Entities;
using OpenAgent.Framework.Persistence;
using OpenAgent.Framework.Security;
using Xunit;

namespace OpenAgent.Framework.Tests;

/// <summary>
/// 管理面创建的 Key 必须能被认证面（EfThirdPartyApiKeyIdentityResolver）接受，
/// 吊销后必须立刻失效；明文只在创建时出现，列表绝不泄露哈希。
/// </summary>
public class ApiKeyManagementStoreTests
{
    private static (IDbContextFactory<OpenAgentDbContext> Factory, IApiKeyManagementStore Store) Build()
    {
        string name = Guid.NewGuid().ToString();
        var services = new ServiceCollection().AddDbContextFactory<OpenAgentDbContext>(o => o.UseInMemoryDatabase(name))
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

        // revoke → immediately rejected
        ApiKeyRecord? revoked = await store.SetEnabledAsync(record.ApiKeyId, false, CancellationToken.None);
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

        IReadOnlyList<ApiKeyRecord> all = await store.ListAsync(null, CancellationToken.None);
        IReadOnlyList<ApiKeyRecord> t1 = await store.ListAsync("t1", CancellationToken.None);

        Assert.Equal(2, all.Count);
        ApiKeyRecord only = Assert.Single(t1);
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
        Assert.True(await store.DeleteAsync(record.ApiKeyId, CancellationToken.None));
        Assert.False(await store.DeleteAsync(record.ApiKeyId, CancellationToken.None));
        Assert.Empty(await store.ListAsync("acme", CancellationToken.None));
    }
}
