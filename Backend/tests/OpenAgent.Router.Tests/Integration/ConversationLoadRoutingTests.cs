using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OpenAgent.Engine.Hosting.Authentication;
using OpenAgent.Router.Routing;
using StackExchange.Redis;
using Xunit;

namespace OpenAgent.Router.Tests.Integration;

public sealed class ConversationLoadRoutingTests
{
    [Fact]
    public async Task NewChat_AvoidsFullEngine_AndKeepsAffinityForChatStreamAndCancel()
    {
        HashSet<string> existing = [];
        HashSet<string> secondOnly = [];
        await using TestEngineHost first = new("first", conversationExists: id => existing.Contains(id) && !secondOnly.Contains(id));
        await using TestEngineHost second = new("second", conversationExists: existing.Contains);
        await first.StartAsync();
        await second.StartAsync();
        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RouterSettings:ServiceDiscovery:AllowedHosts:0"] = "127.0.0.1",
            ["RouterSettings:ServiceDiscovery:FailureThreshold"] = "1"
        }).Build();
        int firstLoad = 10;
        int secondLoad = 20;
        var db = new Mock<IDatabase>();
        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(x => x.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(db.Object);
        db.Setup(x => x.SetMembersAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(new RedisValue[] { "first", "second" });
        db.Setup(x => x.StringGetAsync(It.IsAny<RedisKey[]>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(() => new RedisValue[]
            {
                Entry("first", first.Endpoint, firstLoad), Entry("second", second.Endpoint, secondLoad)
            });
        using var cache = new EngineRegistrySnapshotCache(redis.Object,
            NullLogger<EngineRegistrySnapshotCache>.Instance, config);
        var health = new EndpointHealthTracker(config);
        var discovery = new RedisServiceDiscoveryRouteTable(cache,
            NullLogger<RedisServiceDiscoveryRouteTable>.Instance, new JumpHashConsistentHashRing(), health);
        var routes = new CompositeRouteTable(discovery, new InMemoryRouteTable(config),
            NullLogger<CompositeRouteTable>.Instance);
        await cache.RefreshAsync();
        using RouterApplicationFactory factory = new(first.Endpoint, 100, 200);
        using var configured = factory.WithWebHostBuilder(host => host.ConfigureServices(services =>
        {
            services.RemoveAll<IRouteTable>();
            services.AddSingleton<IRouteTable>(routes);
            services.PostConfigure<AgentAuthenticationOptions>(options => options.BasicTenantId = "tenant-1");
        }));
        using HttpClient client = configured.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:admin")));

        string[] ids = Enumerable.Range(0, 100).Select(i => $"chat-{i}")
            .Where(id => routes.GetTargetEndpoint("chat", "tenant-1", id) == first.Endpoint)
            .Take(4).ToArray();
        Assert.Equal(4, ids.Length);
        existing.Add(ids[3]);
        await AssertChatAsync(ids[0], "first");
        firstLoad = 100;
        await cache.RefreshAsync();
        await AssertChatAsync(ids[0], "first");
        await AssertChatAsync(ids[3], "first");
        await AssertChatAsync(ids[1], "second", "default");

        // The overflow conversation exists only on its assigned engine.
        secondOnly.Add(ids[1]);
        existing.Add(ids[1]);
        secondLoad = 100;
        await cache.RefreshAsync();
        await AssertChatAsync(ids[2], "first");
        firstLoad = 0;
        await cache.RefreshAsync();
        await AssertChatAsync(ids[1], "second");
        string stop = $"/api/v1/agent/tasks/turn-1/stop?conversationId={ids[1]}";
        using var queryOnly = await client.PostAsync(stop, null);
        Assert.Equal("second", await queryOnly.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Add("X-Conversation-Id", ids[0]);
        using var staleHeader = await client.PostAsync(stop, null);
        Assert.Equal("second", await staleHeader.Content.ReadAsStringAsync());
        string path = $"/api/v1/agent/conversations/{ids[1]}";
        Assert.Equal("second", await client.GetStringAsync($"{path}/stream"));
        using var cancel = await client.PostAsync($"{path}/cancel", null);
        Assert.Equal("second", await cancel.Content.ReadAsStringAsync());

        // After replication the ordinary hash is a valid fallback when the overflow engine is quarantined.
        secondOnly.Clear();
        health.ReportFailure(second.Endpoint);
        Assert.Equal("first", await client.GetStringAsync($"{path}/stream"));
        await AssertChatAsync(ids[1], "first");

        async Task AssertChatAsync(string conversationId, string expected, string? agentId = null)
        {
            using var response = await client.PostAsJsonAsync("/api/v1/agent/chat",
                new { message = "hello", context = new { conversationId, agentId } });
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(expected, result.GetProperty("message").GetString());
            existing.Add(conversationId);
        }
    }

    private static RedisValue Entry(string id, string endpoint, int load) =>
        JsonSerializer.Serialize(new EngineRegistryEntry
        {
            EngineId = id, Host = "127.0.0.1", Port = new Uri(endpoint).Port,
            LastHeartbeat = DateTime.UtcNow, Load = load, Intents = ["chat"]
        });
}
