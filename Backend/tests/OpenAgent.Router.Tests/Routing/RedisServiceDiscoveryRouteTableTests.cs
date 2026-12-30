using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OpenAgent.Router.Routing;
using StackExchange.Redis;
using Xunit;

namespace OpenAgent.Router.Tests.Routing;

public class RedisServiceDiscoveryRouteTableTests
{
    [Fact]
    public void EngineRegistryEntry_Serialization_OmitsCachedEndpoint()
    {
        var entry = new EngineRegistryEntry { EngineId = "e1", Host = "127.0.0.1", Port = 8080 };

        Assert.Equal("http://127.0.0.1:8080", entry.Endpoint);
        string json = JsonSerializer.Serialize(entry);
        Assert.DoesNotContain("Endpoint", json, StringComparison.Ordinal);
        Assert.Equal("http://127.0.0.1", new EngineRegistryEntry { Host = "127.0.0.1", Port = 80 }.Endpoint);
    }

    [Fact]
    public async Task RouteTable_IntentLoadOrderBoundAndHealthFilter_BehaveAsExpected()
    {
        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RouterSettings:ServiceDiscovery:AllowedHosts:0"] = "127.0.0.1",
            ["RouterSettings:ServiceDiscovery:FailureThreshold"] = "1",
            ["RouterSettings:ServiceDiscovery:FailureQuarantineSeconds"] = "30"
        }).Build();

        EngineRegistryEntry[] entries =
        [
            new() { EngineId = "e1", Host = "127.0.0.1", Port = 5101, Load = 5, LastHeartbeat = DateTime.UtcNow, Intents = ["chat"] },
            new() { EngineId = "e2", Host = "127.0.0.1", Port = 5102, Load = 5, LastHeartbeat = DateTime.UtcNow, Intents = ["CHAT"] },
            new() { EngineId = "e3", Host = "127.0.0.1", Port = 5103, Load = 1, LastHeartbeat = DateTime.UtcNow, Intents = ["files"] }
        ];
        var db = new Mock<IDatabase>();
        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(x => x.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(db.Object);
        db.Setup(x => x.SetMembersAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync([new RedisValue("e1"), new RedisValue("e2"), new RedisValue("e3")]);
        db.Setup(x => x.StringGetAsync(It.IsAny<RedisKey[]>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(entries.Select(e => JsonSerializer.Serialize(e)).Select(s => (RedisValue)s).ToArray());

        using var cache = new EngineRegistrySnapshotCache(redis.Object, NullLogger<EngineRegistrySnapshotCache>.Instance, config);
        var health = new EndpointHealthTracker(config);
        var table = new RedisServiceDiscoveryRouteTable(cache,
            NullLogger<RedisServiceDiscoveryRouteTable>.Instance, new JumpHashConsistentHashRing(), health);
        await cache.RefreshAsync();

        Assert.Equal("http://127.0.0.1:5101", table.GetTargetEndpoint(" chat ", "tenant", null));
        Assert.Equal("http://127.0.0.1:5103", table.GetTargetEndpoint("files", "tenant", null));
        Assert.Null(table.GetTargetEndpoint("other-intent", "tenant", null));

        Assert.Equal("http://127.0.0.1:5101", table.BoundEndpoint("e1", "conv-1"));
        Assert.Null(table.BoundEndpoint("e3", "conv-1"));
        Assert.Null(table.BoundEndpoint("missing", "conv-1"));
        Assert.Null(table.BoundEndpoint(null, "conv-1"));

        health.ReportFailure("http://127.0.0.1:5101");
        Assert.Null(table.BoundEndpoint("e1", "conv-1"));
        Assert.Equal("http://127.0.0.1:5102", table.GetTargetEndpoint("chat", "tenant", null));
    }
}
