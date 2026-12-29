using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using OpenAgent.Router.Models;
using OpenAgent.Router.Routing;
using StackExchange.Redis;
using Xunit;

namespace OpenAgent.Router.Tests.Routing;

public class ConversationProviderStoreTests
{
    [Fact]
    public async Task BindAsync_ConcurrentProviderClaims_FirstProviderWinsWithinTenant()
    {
        var services = new ServiceCollection();
        services.AddDistributedMemoryCache();
        using ServiceProvider serviceProvider = services.BuildServiceProvider();
        var store = new ConversationProviderStore(
            serviceProvider.GetRequiredService<IDistributedCache>());
        var engine = new ConversationProviderAffinity(
            "self-engine",
            ConversationAffinityState.Pending);
        var partner = new ConversationProviderAffinity(
            "partner",
            ConversationAffinityState.Pending);

        ConversationProviderAffinity first = await store.BindAsync(
            "tenant-1",
            "conversation-1",
            engine,
            CancellationToken.None);
        ConversationProviderAffinity second = await store.BindAsync(
            "tenant-1",
            "conversation-1",
            partner,
            CancellationToken.None);
        ConversationProviderAffinity otherTenant = await store.BindAsync(
            "tenant-2",
            "conversation-1",
            partner,
            CancellationToken.None);

        Assert.Equal("self-engine", first.ProviderId);
        Assert.Equal("self-engine", second.ProviderId);
        Assert.Equal("partner", otherTenant.ProviderId);
    }

    [Theory]
    [InlineData("""{"providerId":"self-engine","state":0}""", null)]
    [InlineData("""{"providerId":"self-engine","state":0,"engineId":"winner"}""", "winner")]
    public async Task BindAsync_ExistingRedisBindingKeepsWinningEngine(string stored, string? expected)
    {
        var database = new Mock<IDatabase>();
        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(x => x.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(database.Object);
        // SET NX loses to another Router. Read its binding, including records written before EngineId.
        database.Setup(x => x.StringGetAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisValue)stored);
        var store = new ConversationProviderStore(Mock.Of<IDistributedCache>(), redis.Object);

        var result = await store.BindAsync("tenant-1", "conversation-1",
            new ConversationProviderAffinity("self-engine", ConversationAffinityState.Pending, "loser"),
            CancellationToken.None);

        Assert.Equal(expected, result.EngineId);
    }

    [Theory]
    [InlineData("tenant-1", "conversation-1")]
    [InlineData("租户-😀", "会话-🥐")]
    [InlineData("", "")]
    [InlineData(null, "conversation-1")]
    [InlineData("tenant-1", null)]
    public async Task AffinityKey_UsesUppercaseSha256OfNullSeparatedIdentifiers(string? tenantId, string? conversationId)
    {
        string key = await CaptureSetKeyAsync(tenantId!, conversationId!);
        string expected = $"openagent:router:conversation-provider:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{tenantId}\0{conversationId}")))}";
        Assert.Equal(expected, key);
    }

    [Fact]
    public async Task AffinityKey_MatchesKnownAnswer()
    {
        Assert.Equal(
            "openagent:router:conversation-provider:321A2A1408318435E59A068BDC16DEBAF0ADEB9D5C77AE8DD3DD344FC7048D8B",
            await CaptureSetKeyAsync("tenant-1", "conversation-1"));
    }

    [Fact]
    public async Task AffinityKey_LongIdentifiersKeepSameFormat()
    {
        string tenantId = new('t', 600);
        string conversationId = new('c', 700);
        string expected = $"openagent:router:conversation-provider:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{tenantId}\0{conversationId}")))}";
        Assert.Equal(expected, await CaptureSetKeyAsync(tenantId, conversationId));
    }

    private static async Task<string> CaptureSetKeyAsync(string tenantId, string conversationId)
    {
        var database = new Mock<IDatabase>();
        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(value => value.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(database.Object);
        var store = new ConversationProviderStore(
            new Mock<IDistributedCache>().Object, redis.Object);
        await store.SetAsync(tenantId, conversationId,
            new ConversationProviderAffinity("self-engine", ConversationAffinityState.Pending),
            CancellationToken.None);
        var set = Assert.Single(database.Invocations, item => item.Method.Name == nameof(IDatabase.StringSetAsync));
        return ((RedisKey)set.Arguments[0]!).ToString();
    }

    [Fact]
    public async Task AffinityKeys_AppliedWithExpiration()
    {
        var database = new Mock<IDatabase>();
        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(value => value.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(database.Object);
        var store = new ConversationProviderStore(
            new Mock<IDistributedCache>().Object, redis.Object);
        var affinity = new ConversationProviderAffinity(
            "self-engine",
            ConversationAffinityState.Pending);

        await store.SetAsync("tenant-1", "conversation-1", affinity, CancellationToken.None);
        await store.BindAsync("tenant-1", "conversation-2", affinity, CancellationToken.None);

        // Affinity keys must carry an expiry on every write (any overload),
        // otherwise they grow without bound as conversations accumulate.
        var stringSets = database.Invocations
            .Where(invocation => invocation.Method.Name == nameof(IDatabase.StringSetAsync))
            .ToList();
        Assert.Equal(2, stringSets.Count);
        Assert.All(stringSets, invocation => Assert.Contains(
            invocation.Arguments, argument => argument is TimeSpan ttl && ttl > TimeSpan.Zero));
    }
}