using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Engine.Models;
using OpenAgent.Engine.Registry;
using StackExchange.Redis;
using Xunit;

namespace OpenAgent.Engine.Tests.Registry;

public class RedisRegistryTests
{
    [Fact]
    public async Task RegisterAsync_Success_StoresEntryAndAddsIndexMember()
    {
        FakeRedisConnectionProvider redis = new();
        RedisRegistry registry = CreateRegistry(redis);

        await registry.RegisterAsync();

        Assert.True(registry.IsRegistered);
        RedisValue[] indexed = await redis.SetMembersAsync(RedisRegistry.RegistryIndexKey);
        string engineId = Assert.Single(indexed).ToString();
        RedisValue value = await redis.StringGetAsync($"engine:registry:{engineId}");
        using JsonDocument payload = JsonDocument.Parse(value.ToString());
        Assert.Equal("chat", payload.RootElement.GetProperty("Intents")[0].GetString());
    }

    [Fact]
    public async Task DeregisterAsync_RegisteredEngine_RemovesEntryAndIndexMember()
    {
        FakeRedisConnectionProvider redis = new();
        RedisRegistry registry = CreateRegistry(redis);
        await registry.RegisterAsync();

        await registry.DeregisterAsync();

        Assert.False(registry.IsRegistered);
        Assert.Empty(await redis.SetMembersAsync(RedisRegistry.RegistryIndexKey));
    }

    [Fact]
    public async Task RegisterAsync_MemoryPressure_RefreshesLoadOnInitialAndRepeatedRegistration()
    {
        FakeRedisConnectionProvider redis = new();
        AdmissionLoad load = new() { UnderPressure = true };
        RedisRegistry registry = CreateRegistry(redis, load);

        await registry.RegisterAsync();
        string id = Assert.Single(await redis.SetMembersAsync(RedisRegistry.RegistryIndexKey)).ToString();
        async Task<int> ReadLoadAsync()
        {
            RedisValue value = await redis.StringGetAsync($"engine:registry:{id}");
            using JsonDocument entry = JsonDocument.Parse(value.ToString());
            return entry.RootElement.GetProperty("Load").GetInt32();
        }

        Assert.Equal(100, await ReadLoadAsync());
        load.UnderPressure = false;
        await registry.HeartbeatAsync();
        Assert.InRange(await ReadLoadAsync(), 0, 99);
        await registry.DeregisterAsync();
        load.UnderPressure = true;
        await registry.RegisterAsync();
        Assert.Equal(100, await ReadLoadAsync());
    }

    private sealed class AdmissionLoad : ITurnAdmissionLoadSource
    {
        public bool UnderPressure { get; set; }
        public TurnAdmissionLoad GetLoad() => new(0, 0, 8, UnderPressure);
    }

    private static RedisRegistry CreateRegistry(FakeRedisConnectionProvider redis, ITurnAdmissionLoadSource? load = null)
    {
        HeartbeatOptions options = new()
        {
            AdvertisedHost = "engine",
            AdvertisedPort = 5208,
            Intents = ["CHAT", "chat"]
        };
        return new RedisRegistry(
            redis,
            new StaticOptionsMonitor(options),
            NullLogger<RedisRegistry>.Instance,
            admissionLoad: load);
    }

    private sealed class StaticOptionsMonitor(HeartbeatOptions value) : IOptionsMonitor<HeartbeatOptions>
    {
        public HeartbeatOptions CurrentValue => value;
        public HeartbeatOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<HeartbeatOptions, string?> listener) => null;
    }
}
