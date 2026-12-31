using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Framework.Conversations;
using StackExchange.Redis;
using Xunit;

namespace OpenAgent.Framework.Tests.Conversations;

public sealed class RedisChatTaskSignalsTests
{
    private readonly Mock<IDatabase> _db = new();
    private readonly RedisChatTaskSignals _signals;
    private readonly ChatTaskKey _key = new("tenant", "user", "conversation", "turn");

    public RedisChatTaskSignalsTests()
    {
        var connection = new Mock<IConnectionMultiplexer>();
        connection.Setup(c => c.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(_db.Object);
        _signals = new RedisChatTaskSignals(connection.Object, NullLogger<RedisChatTaskSignals>.Instance);
    }

    [Fact]
    public async Task ReadAsync_BatchesSignalsAndPreservesOrderAcrossTimeout()
    {
        var keys = Enumerable.Range(0, 130).Select(i => _key with { TurnId = i.ToString() }).ToArray();
        var values = new RedisValue[128];
        values[0] = "live";
        values[^1] = "stop";
        _db.SetupSequence(db => db.StringGetAsync(It.IsAny<RedisKey[]>(), CommandFlags.None))
            .ReturnsAsync(values).ThrowsAsync(new TimeoutException());

        var states = await _signals.ReadAsync(keys, default);

        Assert.Equal(ChatTaskSignal.Live, states[0]);
        Assert.Equal(ChatTaskSignal.Missing, states[1]);
        Assert.Equal(ChatTaskSignal.Stopping, states[127]);
        Assert.All(states[128..], state => Assert.Equal(ChatTaskSignal.Unavailable, state));
        _db.Verify(db => db.StringGetAsync(It.IsAny<RedisKey[]>(), CommandFlags.None), Times.Exactly(2));
    }

    [Fact]
    public async Task RequestStopAsync_SeparatesOwnerAndConversationEvenWithDelimiters()
    {
        var keys = new HashSet<RedisKey>();
        _db.Setup(db => db.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(),
                It.IsAny<RedisValue[]>(), CommandFlags.None))
            .Returns((string _, RedisKey[] pair, RedisValue[] _, CommandFlags _) =>
            {
                Assert.Equal(2, pair.Length);
                Assert.All(pair, key => Assert.True(keys.Add(key)));
                return Task.FromResult(RedisResult.Create((RedisValue)1));
            });
        var original = _key with { TenantId = "a:b", UserId = "c" };
        foreach (var key in new[] { original, original with { TenantId = "a", UserId = "b:c" },
            original with { ConversationId = "other" } })
            Assert.Equal(ChatTaskSignal.Stopping, await _signals.RequestStopAsync(key, default));
    }

    [Fact]
    public async Task RequestStopAsync_Disconnected_DistinguishesFailureFromMissingSignal()
    {
        _db.Setup(db => db.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(),
                It.IsAny<RedisValue[]>(), CommandFlags.None))
            .ThrowsAsync(new RedisConnectionException(ConnectionFailureType.UnableToConnect, "offline"));

        Assert.Equal(ChatTaskSignal.Unavailable, await _signals.RequestStopAsync(_key, default));
    }

    [Fact]
    public async Task WatchAsync_LocalCancellation_PublishesStopBeforeFinalization()
    {
        using var lifetime = new CancellationTokenSource();
        using var execution = new CancellationTokenSource();
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _db.Setup(db => db.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), null, CommandFlags.None))
            .ReturnsAsync(RedisResult.Create((RedisValue)"live"));
        _db.Setup(db => db.StringSetAsync(It.IsAny<RedisKey>(), "stop", TimeSpan.FromSeconds(30), false, When.Always, CommandFlags.None))
            .Callback(() => sent.TrySetResult()).ReturnsAsync(true);

        var watch = _signals.WatchAsync(_key, () => Assert.Fail("Unexpected remote stop"), execution.Token, lifetime.Token);
        try
        {
            execution.Cancel();
            await sent.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(watch.IsCompleted);
        }
        finally
        {
            lifetime.Cancel();
            await watch;
        }
    }
}
