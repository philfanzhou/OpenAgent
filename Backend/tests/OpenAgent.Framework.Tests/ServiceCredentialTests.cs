using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenAgent.Framework.Entities;
using OpenAgent.Framework.Security;
using Microsoft.Extensions.Logging.Abstractions;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Security;
using Xunit;

namespace OpenAgent.Framework.Tests;

public class ServiceCredentialTests
{
    private sealed class Owner(string id) : ICurrentUserContext
    {
        public string UserId => id;
        public string TenantId => "org";
        public bool IsAuthenticated => true;
        public IReadOnlyList<string> Roles => [];
        public bool IsInRole(string role) => false;
    }

    [Fact]
    public async Task ScopedConversationsNeverAppearInOtherPartitionsOrLegacyHistory()
    {
        string name = Guid.NewGuid().ToString();
        await using var services = new ServiceCollection().AddDbContextFactory<OpenAgentDbContext>(options =>
            options.UseInMemoryDatabase(name)).BuildServiceProvider();
        var factory = services.GetRequiredService<IDbContextFactory<OpenAgentDbContext>>();
        string[] users = ["legacy", "oa1_" + new string('a', 64), "oa1_" + new string('b', 64)];
        EfCoreConversationStore Store(string user) => new(factory, new Owner(user), NullLogger<EfCoreConversationStore>.Instance);
        foreach (var user in users)
            Assert.True(await Store(user).CreateAsync(new ConversationRecord
            {
                ConversationId = "c" + user[^1], UserId = user, TenantId = "org", Type = ConversationType.User
            }));
        foreach (var user in users)
        {
            var store = Store(user);
            Assert.Equal(user, Assert.Single(await store.ListConversationsAsync("org", 0, 20)).UserId);
            foreach (var other in users.Where(id => id != user))
            {
                Assert.Null(await store.GetRecordAsync("org", "c" + other[^1]));
                Assert.False(await store.SoftDeleteAsync("org", "c" + other[^1]));
            }
        }
    }

    [Fact]
    public async Task RotationRevocationAndExpirationAreCheckedOnEveryRequest()
    {
        var name = Guid.NewGuid().ToString();
        await using var services = new ServiceCollection().AddDbContextFactory<OpenAgentDbContext>(options =>
            options.UseInMemoryDatabase(name)).BuildServiceProvider();
        var factory = services.GetRequiredService<IDbContextFactory<OpenAgentDbContext>>();
        await using var db = factory.CreateDbContext();
        var resolver = new EfThirdPartyApiKeyIdentityResolver(factory);
        ThirdPartyApiKeyEntity Key(string raw, int days) => new()
        {
            ApiKeyId = Guid.NewGuid().ToString(), Name = "synthetic",
            KeyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))),
            TenantId = "test", UserId = "service", IsEnabled = true, ExpiresAt = DateTimeOffset.UtcNow.AddDays(days)
        };
        var old = Key("old", 1);
        db.ThirdPartyApiKeys.AddRange(old, Key("expired", -1));
        await db.SaveChangesAsync();
        Assert.Null(await resolver.ResolveAsync("expired"));
        Assert.Equal("service", (await resolver.ResolveAsync("old"))?.UserId);
        old.IsEnabled = false;
        db.ThirdPartyApiKeys.Add(Key("new", 1));
        await db.SaveChangesAsync();
        Assert.Null(await resolver.ResolveAsync("old"));
        Assert.Equal("service", (await resolver.ResolveAsync("new"))?.UserId);
    }
}
