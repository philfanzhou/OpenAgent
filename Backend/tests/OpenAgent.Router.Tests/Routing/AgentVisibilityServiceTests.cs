using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http.Json;
using System.Security.Claims;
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
    public async Task Catalog_WithoutRedis_StillFiltersByAgentBoundary()
    {
        AgentUserContext user = new() { UserId = "caller" };
        Mock<IAgentAccessBoundary> boundary = new();
        boundary.Setup(b => b.Allows(user, "allowed")).Returns(true);
        AgentVisibilityService service = new(NullLogger<AgentVisibilityService>.Instance, boundary: boundary.Object);
        var visible = await service.GetAuthorizedAgentsAsync(user,
            [new() { AgentId = "allowed" }, new() { AgentId = "other" }], default);
        Assert.Equal("allowed", Assert.Single(visible).AgentId);
    }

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
        AgentVisibilityService access = new(
            NullLogger<AgentVisibilityService>.Instance, redis.Object, clock);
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
    public async Task Catalog_UnknownAcl_KeepsOnlyIndependentEntriesAndAllowsRetry(string failure)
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
        AgentVisibilityService access = new(
            NullLogger<AgentVisibilityService>.Instance, redis.Object, new TestClock());
        AgentSummary[] agents = [new() { AgentId = "public" }, new() { AgentId = "private" }];
        AgentUserContext user = new() { UserId = "reader" };

        Assert.Same(agents[0], Assert.Single(await access.GetAuthorizedAgentsAsync(user, agents, default)));
        AgentRoutingException error = await Assert.ThrowsAsync<AgentRoutingException>(() =>
            access.GetAuthorizedAgentsAsync(user, [agents[1]], default));
        Assert.Equal(503, error.StatusCode);
        Assert.Equal("agent-authorization-unavailable", error.Code);
        broken.ReturnsAsync("""{"AllowedUserIds":["owner"]}""");
        Assert.Same(agents[0], Assert.Single(await access.GetAuthorizedAgentsAsync(user, agents, default)));
        database.Verify(db => db.StringGetAsync("agent:acl:public", CommandFlags.None), Times.Once);
        database.Verify(db => db.StringGetAsync("agent:acl:private", CommandFlags.None), Times.Exactly(3));
    }

    [Fact]
    public async Task Catalog_CancelledLookup_DoesNotStartAnotherBatch()
    {
        Mock<IDatabase> database = new();
        Mock<IConnectionMultiplexer> redis = new();
        redis.Setup(value => value.GetDatabase(-1, null)).Returns(database.Object);
        TaskCompletionSource<RedisValue> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        database.Setup(db => db.StringGetAsync(It.IsAny<RedisKey>(), CommandFlags.None)).Returns(release.Task);
        AgentVisibilityService access = new(NullLogger<AgentVisibilityService>.Instance, redis.Object);
        AgentSummary[] agents = Enumerable.Range(0, 100).Select(i => new AgentSummary { AgentId = $"a{i}" }).ToArray();
        using CancellationTokenSource cancellation = new();

        var pending = access.GetAuthorizedAgentsAsync(new AgentUserContext { UserId = "owner" }, agents, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        release.SetResult(RedisValue.Null);
        database.Verify(db => db.StringGetAsync(It.IsAny<RedisKey>(), CommandFlags.None), Times.Exactly(64));
    }

    [Theory]
    [InlineData("t", "u", true)]
    [InlineData("offline", "u", false)]
    [InlineData("other", "u", false)]
    [InlineData("t", "other", false)]
    public async Task RouterRoleAclUsesOnlyMatchingEngineAssignment(string tenant, string subject, bool matches)
    {
        var context = new DefaultHttpContext();
        context.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("sub", "u"), new Claim("tid", "t"), new Claim("roles", "Admin"),
            new Claim("groups", "owners"), new Claim("scope", "agent.admin")], "Bearer"));
        context.Request.Headers.Authorization = "Bearer test-token";
        var handler = new RoleHandler(tenant, subject);
        using var client = new HttpClient(handler);
        var routes = new Mock<IRouteTable>();
        routes.Setup(r => r.GetTargetEndpoint("chat")).Returns("https://engine.example");
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(c => c.CreateClient("PlatformRoles")).Returns(client);
        using var services = new ServiceCollection().AddScoped(_ => new EngineRoleReader(clients.Object, routes.Object))
            .BuildServiceProvider();
        context.RequestServices = services;
        await new JwtUserContextMiddleware(_ => Task.CompletedTask, NullLogger<JwtUserContextMiddleware>.Instance)
            .InvokeAsync(context);
        var user = Assert.IsType<AgentUserContext>(context.Features.Get<IAgentUserContext>());
        Assert.Empty(user.Roles);
        Assert.Empty(user.Groups);
        Assert.Empty(user.Claims);
        Mock<IConnectionMultiplexer> redis = new();
        Mock<IDatabase> db = new();
        redis.Setup(r => r.GetDatabase(-1, null)).Returns(db.Object);
        db.Setup(d => d.StringGetAsync("agent:acl:sales", CommandFlags.None))
            .ReturnsAsync("""{"AllowedRoles":["Sales"]}""");
        db.Setup(d => d.StringGetAsync("agent:acl:ops", CommandFlags.None))
            .ReturnsAsync("""{"AllowedRoles":["Admin"],"AllowedGroups":["owners"]}""");
        var http = new Mock<IHttpContextAccessor>();
        http.SetupGet(h => h.HttpContext).Returns(context);
        AgentVisibilityService service = new(NullLogger<AgentVisibilityService>.Instance, redis.Object, http: http.Object);
        if (!matches)
        {
            await Assert.ThrowsAsync<AgentRoutingException>(() => service.IsAgentVisibleToUserAsync("sales", user));
            db.Setup(d => d.StringGetAsync("agent:acl:public", CommandFlags.None)).ReturnsAsync(RedisValue.Null);
            var visible = await service.GetAuthorizedAgentsAsync(user,
                [new() { AgentId = "sales" }, new() { AgentId = "public" }], default);
            Assert.Equal("public", Assert.Single(visible).AgentId);
            Assert.Equal(1, handler.Calls);
            return;
        }
        Assert.True(await service.IsAgentVisibleToUserAsync("sales", user));
        Assert.False(await service.IsAgentVisibleToUserAsync("ops", user));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task ChannelAclUsesResolvedEmployeeAndRoleWhileKeepingIsolatedOwner()
    {
        var context = new DefaultHttpContext();
        context.Features.Set(new ChannelUser("org", new SsoIdentity("issuer", "alice"), "Sales"));
        context.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("sub", "oa1_partition"), new Claim("tenant_id", "org"),
            new Claim("oa.actor", "worker"), new Claim("role", "Sales")], "delegated"));
        await new JwtUserContextMiddleware(_ => Task.CompletedTask, NullLogger<JwtUserContextMiddleware>.Instance)
            .InvokeAsync(context);
        var user = context.Features.Get<IAgentUserContext>()!;
        Assert.Equal("oa1_partition", user.UserId);
        Mock<IConnectionMultiplexer> redis = new();
        Mock<IDatabase> db = new();
        redis.Setup(r => r.GetDatabase(-1, null)).Returns(db.Object);
        db.Setup(d => d.StringGetAsync("agent:acl:personal", CommandFlags.None))
            .ReturnsAsync("""{"AllowedUserIds":["alice"]}""");
        db.Setup(d => d.StringGetAsync("agent:acl:shared", CommandFlags.None))
            .ReturnsAsync("""{"AllowedRoles":["Sales"]}""");
        db.Setup(d => d.StringGetAsync("agent:acl:service", CommandFlags.None))
            .ReturnsAsync("""{"AllowedUserIds":["worker"]}""");
        AgentVisibilityService service = new(NullLogger<AgentVisibilityService>.Instance, redis.Object);
        Assert.True(await service.IsAgentVisibleToUserAsync("personal", user));
        Assert.True(await service.IsAgentVisibleToUserAsync("shared", user));
        Assert.False(await service.IsAgentVisibleToUserAsync("service", user));
    }

    [Theory]
    [InlineData("groupa", "GroupA", false)]
    [InlineData("GroupA", "GroupA", true)]
    public async Task ApiKeyAclGroupMatch_IsCaseSensitive(string userGroup, string aclGroup, bool expected)
    {
        Mock<IConnectionMultiplexer> redis = new();
        Mock<IDatabase> db = new();
        redis.Setup(r => r.GetDatabase(-1, null)).Returns(db.Object);
        db.Setup(d => d.StringGetAsync("agent:acl:g", CommandFlags.None))
            .ReturnsAsync($"{{\"AllowedGroups\":[\"{aclGroup}\"]}}");
        var user = new AgentUserContext
        {
            UserId = "u",
            IsApiKey = true,
            Groups = [userGroup]
        };
        AgentVisibilityService service = new(NullLogger<AgentVisibilityService>.Instance, redis.Object);

        Assert.Equal(expected, await service.IsAgentVisibleToUserAsync("g", user));
    }

    private sealed class RoleHandler(string tenant, string subject) : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            if (tenant == "offline") throw new HttpRequestException("offline");
            Assert.Equal("/api/v1/agent/current-roles", request.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer test-token", request.Headers.Authorization?.ToString());
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { tenantId = tenant, userId = subject, roles = new[] { "Sales" } })
            });
        }
    }

    private sealed class TestClock : TimeProvider
    {
        internal long Timestamp { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Timestamp;
    }
}
