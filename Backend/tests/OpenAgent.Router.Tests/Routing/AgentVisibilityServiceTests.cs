using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;
using OpenAgent.Router.Models;
using OpenAgent.Router.Security;
using StackExchange.Redis;
using Xunit;

namespace OpenAgent.Router.Tests.Routing;

public sealed class AgentVisibilityServiceTests
{
    [Fact]
    public async Task Acl_UsesValidSnapshotDuringOutageAndFailsClosedWhenExpired()
    {
        Mock<IConnectionMultiplexer> redis = new();
        Mock<IDatabase> database = new();
        redis.Setup(value => value.GetDatabase(-1, null)).Returns(database.Object);
        const string key = "agent:acl:agent";
        var read = database.Setup(value => value.StringGetAsync(key, CommandFlags.None));
        read.ReturnsAsync("{\"AllowedUserIds\":[\"owner\"]}");
        TestClock clock = new();
        AgentVisibilityService service = new(NullLogger<AgentVisibilityService>.Instance, redis.Object, clock);
        AgentUserContext owner = new() { UserId = "owner" };
        AgentUserContext other = new() { UserId = "other" };

        Assert.True(await service.IsAgentVisibleToUserAsync("agent", owner));
        Assert.False(await service.IsAgentVisibleToUserAsync("agent", other));
        read.ThrowsAsync(new RedisConnectionException(ConnectionFailureType.UnableToConnect, "offline"));
        Assert.True(await service.IsAgentVisibleToUserAsync("agent", owner));
        Assert.False(await service.IsAgentVisibleToUserAsync("agent", other));
        clock.Timestamp += 31;
        AgentRoutingException expired = await Assert.ThrowsAsync<AgentRoutingException>(() => service.IsAgentVisibleToUserAsync("agent", owner));
        Assert.Equal(503, expired.StatusCode);
        Assert.Equal("agent-authorization-unavailable", expired.Code);

        read.ReturnsAsync("{\"AllowedUserIds\":[\"other\"]}");
        Assert.False(await service.IsAgentVisibleToUserAsync("agent", owner));
        Assert.True(await service.IsAgentVisibleToUserAsync("agent", other));
        clock.Timestamp += 31;
        read.ReturnsAsync(RedisValue.Null);
        Assert.True(await service.IsAgentVisibleToUserAsync("agent", owner));
    }

    [Fact]
    public async Task Catalog_ColdLookupsAreBounded_DeduplicatedAndCachedPerId()
    {
        Mock<IDatabase> database = new(MockBehavior.Strict);
        Mock<IConnectionMultiplexer> redis = new();
        redis.Setup(value => value.GetDatabase(-1, null)).Returns(database.Object);
        int calls = 0;
        TaskCompletionSource<RedisValue> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        database.Setup(db => db.StringGetAsync(It.IsAny<RedisKey>(), CommandFlags.None))
            .Returns(() =>
            {
                Interlocked.Increment(ref calls);
                return release.Task;
            });
        TestClock clock = new();
        AgentAccessControl access = new(new AgentVisibilityService(
            NullLogger<AgentVisibilityService>.Instance, redis.Object, clock));
        AgentSummary[] agents = Enumerable.Range(0, 130).Select(i => new AgentSummary { AgentId = $"a{i}" }).ToArray();
        AgentSummary[] catalog = [agents[0], .. agents, agents[0]];
        AgentUserContext user = new() { UserId = "owner" };

        var pending = access.GetAuthorizedAgentsAsync(user, catalog, default);
        Assert.Equal(64, calls); // One bounded wave issued before any GET returns.
        release.SetResult("""{"AllowedUserIds":["owner"]}""");
        Assert.Equal(catalog, await pending);
        Assert.Equal(130, calls);
        Assert.Empty(await access.GetAuthorizedAgentsAsync(new AgentUserContext { UserId = "other" }, catalog, default));
        Assert.Equal(130, calls);

        clock.Timestamp += 30;
        database.Setup(db => db.StringGetAsync(It.IsAny<RedisKey>(), CommandFlags.None))
            .ReturnsAsync("""{"AllowedUserIds":["other"]}""");
        Assert.Empty(await access.GetAuthorizedAgentsAsync(user, catalog, default));
        database.Verify(db => db.StringGetAsync(It.IsAny<RedisKey>(), CommandFlags.None), Times.Exactly(260));
    }

    [Theory]
    [InlineData("wrong-type")]
    [InlineData("invalid")]
    [InlineData("offline")]
    public async Task Catalog_OneUnknownAcl_FailsClosedAndAllowsRetry(string failure)
    {
        Mock<IDatabase> database = new(MockBehavior.Strict);
        Mock<IConnectionMultiplexer> redis = new();
        redis.Setup(value => value.GetDatabase(-1, null)).Returns(database.Object);
        database.Setup(db => db.StringGetAsync("agent:acl:public", CommandFlags.None)).ReturnsAsync(RedisValue.Null);
        var broken = database.Setup(db => db.StringGetAsync("agent:acl:private", CommandFlags.None));
        if (failure == "invalid")
            broken.ReturnsAsync("""{"AllowedGroups":null}""");
        else if (failure == "wrong-type")
            broken.ThrowsAsync(new RedisServerException("WRONGTYPE"));
        else
            broken.ThrowsAsync(new RedisConnectionException(ConnectionFailureType.UnableToConnect, "offline"));
        AgentAccessControl access = new(new AgentVisibilityService(
            NullLogger<AgentVisibilityService>.Instance, redis.Object, new TestClock()));
        AgentSummary[] agents = [new() { AgentId = "public" }, new() { AgentId = "private" }];
        AgentUserContext user = new() { UserId = "reader" };

        AgentRoutingException error = await Assert.ThrowsAsync<AgentRoutingException>(() =>
            access.GetAuthorizedAgentsAsync(user, agents, default));
        Assert.Equal(503, error.StatusCode);
        Assert.Equal("agent-authorization-unavailable", error.Code);
        broken.ReturnsAsync("""{"AllowedUserIds":["owner"]}""");
        Assert.Same(agents[0], Assert.Single(await access.GetAuthorizedAgentsAsync(user, agents, default)));
        database.Verify(db => db.StringGetAsync("agent:acl:public", CommandFlags.None), Times.Once);
        database.Verify(db => db.StringGetAsync("agent:acl:private", CommandFlags.None), Times.Exactly(2));
    }

    [Fact]
    public async Task Catalog_CancelledLookup_DoesNotStartAnotherBatch()
    {
        Mock<IDatabase> database = new();
        Mock<IConnectionMultiplexer> redis = new();
        redis.Setup(value => value.GetDatabase(-1, null)).Returns(database.Object);
        TaskCompletionSource<RedisValue> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        database.Setup(db => db.StringGetAsync(It.IsAny<RedisKey>(), CommandFlags.None)).Returns(release.Task);
        AgentAccessControl access = new(new AgentVisibilityService(NullLogger<AgentVisibilityService>.Instance, redis.Object));
        AgentSummary[] agents = Enumerable.Range(0, 100).Select(i => new AgentSummary { AgentId = $"a{i}" }).ToArray();
        using CancellationTokenSource cancellation = new();

        var pending = access.GetAuthorizedAgentsAsync(new AgentUserContext { UserId = "owner" }, agents, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        release.SetResult(RedisValue.Null);
        database.Verify(db => db.StringGetAsync(It.IsAny<RedisKey>(), CommandFlags.None), Times.Exactly(64));
    }

    private sealed class TestClock : TimeProvider
    {
        internal long Timestamp { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Timestamp;
    }
}
