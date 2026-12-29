using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http.Json;
using System.Security.Claims;
using Moq;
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
