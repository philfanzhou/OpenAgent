using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Hosting.Authentication;
using OpenAgent.Engine.Hosting.Security;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public class AgentAccessTests
{
    private const string Issuer = "https://id.example.org";
    private static readonly AgentAccessPolicy Policy = new()
    {
        Enabled = true, Instance = "west", Audience = "work-api", Issuer = Issuer, TrustedPeers = ["127.0.0.1"],
        Delegates = [new() { Actor = "partner", Agent = "guide", Role = "reader", Tenant = "org", ModelKeys = ["region"] }],
        RestrictServices = true, Services = [new() { Actor = "scanner", Agent = "extract", Tenant = "org" }]
    };
    private static readonly IConfiguration Config = new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["Authentication:Mode"] = "JwtBearer", ["Authentication:Authority"] = Issuer,
            ["Authentication:Audience"] = "interactive", ["Authentication:ClientId"] = "chat",
            ["AgentAccess:Enabled"] = "true", ["AgentAccess:Audience"] = "work-api"
        }).Build();

    private static DefaultHttpContext Chat(string context)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        http.Request.Path = "/api/v1/agent/chat/stream";
        http.Request.ContentType = "application/json";
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"message\":\"help\",\"context\":" + context + "}"));
        http.Request.Headers["X-OpenAgent-Verified-Client"] = "partner";
        return http;
    }

    private static async Task ApplyAsync(HttpContext http)
    {
        var middleware = new AgentAccessMiddleware(_ => Task.CompletedTask, Policy,
            Options.Create(Config.GetSection("Authentication").Get<AgentAuthenticationOptions>()!),
            NullLogger<AgentAccessMiddleware>.Instance);
        await middleware.InvokeAsync(http);
    }

    [Theory]
    [InlineData("catalog", 200)]
    [InlineData("valid", 200)]
    [InlineData("no-owner", 403)]
    [InlineData("changed-owner", 403)]
    [InlineData("missing", 403)]
    [InlineData("outside", 403)]
    [InlineData("multiple", 403)]
    [InlineData("jwt", 403)]
    [InlineData("ordinary-key", 403)]
    [InlineData("bounded", 200)]
    [InlineData("bounded-other-agent", 403)]
    [InlineData("bounded-other-domain", 403)]
    [InlineData("bounded-other-issuer", 403)]
    [InlineData("bounded-no-rule", 403)]
    [InlineData("bounded-partial", 403)]
    [InlineData("downgrade", 403)]
    [InlineData("no-contract", 403)]
    [InlineData("no-agent", 403)]
    [InlineData("no-scope", 403)]
    [InlineData("management", 403)]
    public async Task ChannelAccess_BindsOnlyVerifiedServiceRequests(string scenario, int expected)
    {
        var rule = new AgentAccessRule { Actor = "worker", Tenant = "org", Agent = "office",
            ChannelIssuer = Issuer, ChannelDomains = ["corp.test"] };
        var policy = new AgentAccessPolicy { Instance = "west", RestrictServices = true, Services = [rule] };
        if (scenario == "bounded-no-rule") policy.Services = [];
        if (scenario == "bounded-other-issuer") rule.ChannelIssuer = "https://other.example";
        if (scenario == "bounded-other-domain") rule.ChannelDomains = ["different.test"];
        var employee = new ChannelUser("org", new(Issuer, "alice"), "reader");
        var lookup = new Moq.Mock<IChannelUserResolver>();
        lookup.Setup(x => x.ResolveAsync("org", Issuer, "alice@corp.test", "office", default))
            .Returns(Task.FromResult<ChannelUser?>(scenario == "missing" ? null : employee));
        using var services = new ServiceCollection().AddSingleton(lookup.Object).BuildServiceProvider();
        var http = Chat("""{"agentId":"office"}""");
        http.RequestServices = services;
        var headers = http.Request.Headers;
        headers.Clear();
        headers.ContentType = "application/json";
        headers["X-Agent-Id"] = scenario == "no-agent" ? "other" : "office";
        string owner = AgentAccessPolicy.Owner("west", Issuer, "org", "channel", "worker", "alice", "office", "");
        if (scenario != "downgrade")
        {
            if (scenario != "no-contract") headers[AgentAccessPolicy.ContractHeader] = "channel-v1";
            headers[AgentAccessPolicy.ChannelEmailHeader] = scenario == "outside" ? "alice@out.test" : "Alice@corp.test";
            if (scenario == "multiple") headers.Append(AgentAccessPolicy.ChannelEmailHeader, "b@corp.test");
            if (scenario is not ("catalog" or "no-owner"))
                headers[AgentAccessPolicy.ChannelOwnerHeader] = scenario == "changed-owner" ? "wrong" : owner;
        }
        if (scenario == "catalog")
        {
            http.Request.Method = "GET";
            http.Request.Path = "/api/v1/agent/agents";
        }
        if (scenario == "management") http.Request.Path = "/api/v1/admin/role-access/users";
        string scope = scenario == "no-scope" ? "channel.sso" : "agent.execute model.invoke";
        if (scenario != "ordinary-key") scope += " channel.sso";
        if (scenario.StartsWith("bounded", StringComparison.Ordinal))
        {
            scope += scenario == "bounded-other-agent" ? " channel.agent:other" : " channel.agent:office";
            if (scenario != "bounded-partial") scope += " channel.domain:corp.test";
        }
        http.User = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "worker"),
            new Claim("tenant_id", "org"), new Claim("roles", "service-role"), new Claim("scope", scope)],
            scenario == "jwt" ? "Bearer" : "ApiKey"));
        var middleware = new AgentAccessMiddleware(_ => Task.CompletedTask, policy,
            Options.Create(Config.GetSection("Authentication").Get<AgentAuthenticationOptions>()!),
            NullLogger<AgentAccessMiddleware>.Instance);
        await middleware.InvokeAsync(http);
        Assert.Equal(expected, http.Response.StatusCode);
        if (expected == 403) return;

        Assert.Equal(employee, http.Features.Get<ChannelUser>());
        var user = RequestIdentity.Create(http.User, "org", [], employee.Identity);
        Assert.Equal("reader", Assert.Single(user.Roles));
        Assert.Equal(owner, user.UserId);
        Assert.False(user.IsApiKey);
        if (scenario == "catalog") Assert.Equal(owner, http.Response.Headers[AgentAccessPolicy.ChannelOwnerHeader]);
        using var forward = new HttpRequestMessage();
        AgentAccessPolicy.CopyBoundary(user, forward);
        Assert.Equal("alice@corp.test", Assert.Single(forward.Headers.GetValues(AgentAccessPolicy.ChannelEmailHeader)));
        Assert.Equal(owner, Assert.Single(forward.Headers.GetValues(AgentAccessPolicy.ChannelOwnerHeader)));
        Assert.False(forward.Headers.Contains("X-OpenAgent-Verified-Client"));
    }

    [Fact]
    public async Task DirectTenant_MissingClientIdOnlyBlocksDirectJwt()
    {
        var config = new ConfigurationBuilder().AddConfiguration(Config).AddInMemoryCollection(
            new Dictionary<string, string?> { ["AgentAccess:DirectTenant"] = "org", ["Authentication:ClientId"] = "" }).Build();
        var services = new ServiceCollection().AddLogging();
        services.Configure<AgentAuthenticationOptions>(config.GetSection("Authentication"));
        services.AddAgentAuthentication(config);
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<AgentAuthenticationOptions>>();
        Assert.Equal(AgentAuthenticationMode.JwtBearer, options.Value.Mode);
        var middleware = new AgentAccessMiddleware(_ => Task.CompletedTask, provider.GetRequiredService<AgentAccessPolicy>(),
            options, NullLogger<AgentAccessMiddleware>.Instance);
        var http = new DefaultHttpContext();
        http.User = new(new ClaimsIdentity([new Claim("aud", "interactive"), new Claim("iss", Issuer)], "Bearer"));
        await middleware.InvokeAsync(http);
        Assert.Equal(403, http.Response.StatusCode);
        Assert.Null(TenantIdentityResolver.ResolveClaimsOnly(http.User));
    }

    [Fact]
    public async Task DirectTenant_UsesOnlyConfiguredScopes()
    {
        var http = new DefaultHttpContext();
        http.User = new(new ClaimsIdentity([
            new Claim("client_id", "chat"), new Claim("aud", "interactive"), new Claim("iss", Issuer),
            new Claim("sub", "person"), new Claim("scope", "agent.admin")], "Bearer"));
        var policy = new AgentAccessPolicy { DirectTenant = "org", DirectScopes = ["model.invoke"] };
        var middleware = new AgentAccessMiddleware(_ => Task.CompletedTask, policy,
            Options.Create(Config.GetSection("Authentication").Get<AgentAuthenticationOptions>()!),
            NullLogger<AgentAccessMiddleware>.Instance);
        await middleware.InvokeAsync(http);
        var user = RequestIdentity.Create(http.User, TenantIdentityResolver.ResolveClaimsOnly(http.User), []);
        Assert.Equal("org", user.TenantId);
        Assert.Equal("model.invoke", user.Claims["oa.direct_scope"]);
        Assert.False(user.Claims.ContainsKey("scope"));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("wrong-peer")]
    [InlineData("wrong-actor")]
    [InlineData("wrong-role")]
    [InlineData("expired")]
    [InlineData("conflict")]
    [InlineData("wrong-audience")]
    [InlineData("audience-slash")]
    [InlineData("wrong-issuer")]
    [InlineData("direct")]
    public async Task JwtDispatchAndScopedIdentity(string scenario)
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "test" };
        var services = new ServiceCollection().AddLogging();
        services.AddAgentAuthentication(Config);
        services.Configure<JwtBearerOptions>("Bearer", options =>
        {
            options.Configuration = new OpenIdConnectConfiguration { Issuer = Issuer };
            options.Configuration.SigningKeys.Add(key);
        });
        using var provider = services.BuildServiceProvider();
        var http = Chat("""{"agentId":"guide","scopeId":"Case_4","externalContext":{"region":"north"}}""");
        http.RequestServices = provider;
        var now = DateTime.UtcNow;
        var payload = new JwtPayload(scenario == "wrong-issuer" ? "https://other.example.org" : Issuer,
            scenario switch
            {
                "wrong-audience" => "foreign", "audience-slash" => "work-api/",
                "direct" => "interactive", _ => "work-api"
            },
            [], now.AddSeconds(-10), now.AddSeconds(scenario == "expired" ? -1 : 120), now.AddSeconds(-10))
        {
            ["sub"] = "account", ["role"] = scenario == "wrong-role" ? "other" : "reader",
            ["act"] = new Dictionary<string, string> { ["sub"] = "partner" },
            ["tenant_id"] = "org", ["scope"] = "agent.execute model.invoke", ["jti"] = "unique"
        };
        var raw = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            new JwtHeader(new SigningCredentials(key, SecurityAlgorithms.RsaSha256)) { ["typ"] = "at+jwt" }, payload));
        http.Request.Headers.Authorization = "Bearer " + raw;
        var ticket = await http.AuthenticateAsync();
        if (scenario is "wrong-audience" or "wrong-issuer" or "audience-slash") { Assert.False(ticket.Succeeded); return; }
        Assert.True(ticket.Succeeded, ticket.Failure?.Message);
        http.User = ticket.Principal!;
        if (scenario == "wrong-peer") http.Connection.RemoteIpAddress = IPAddress.IPv6Loopback;
        if (scenario == "wrong-actor") http.Request.Headers["X-OpenAgent-Verified-Client"] = "other";
        if (scenario == "conflict") http.Request.Headers["X-OpenAgent-Scope-Id"] = "case_4";
        await ApplyAsync(http);
        if (scenario != "valid") { Assert.Equal(403, http.Response.StatusCode); return; }
        Assert.Equal(200, http.Response.StatusCode);
        OpenAgent.Contracts.Security.IAgentUserContext user = RequestIdentity.Create(http.User, "org", []);
        Assert.True(user.IsDelegated);
        Assert.True(Policy.Allows(user, "guide"));
        Assert.False(Policy.Allows(user, "other"));
        Assert.Equal("reader", Assert.Single(user.Roles));
        Assert.Equal("agent.execute model.invoke", user.Claims["scope"]);
        Assert.Equal("account", http.User.FindFirst("oa.subject")?.Value);
        Assert.Equal(AgentAccessPolicy.Owner("west", Issuer, "org", "delegated", "partner", "account", "guide", "Case_4"),
            http.User.FindFirst("sub")?.Value);
        Assert.Equal("north", Assert.IsType<Dictionary<string,string>>(http.Items["oa.context"])["region"]);
        Assert.Equal(0, http.Request.Body.Position);
    }

    [Theory]
    [InlineData("Object", 403)]
    [InlineData("SHARES", 403)]
    [InlineData("file123", 200)]
    public async Task ServiceFileReadsExcludeReservedRoutes(string resource, int status)
    {
        var http = Chat("{}");
        http.Request.Method = "GET";
        http.Request.Path = "/api/v1/agent/files/" + resource;
        http.Request.Headers.Remove("X-OpenAgent-Verified-Client");
        http.Request.Headers["X-Agent-Id"] = "extract";
        http.User = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "scanner"),
            new Claim("tenant_id", "org"), new Claim("scope", "agent.execute model.invoke file.read")], "ApiKey"));
        await ApplyAsync(http);
        Assert.Equal(status, http.Response.StatusCode);
    }

    [Fact]
    public void EachBoundaryDimensionPartitionsTheOwner()
    {
        string[] parts = ["instance", Issuer, "tenant", "delegated", "actor", "account", "agent", "Case"];
        var owner = AgentAccessPolicy.Owner(parts);
        foreach (int index in Enumerable.Range(0, parts.Length))
        {
            var other = parts.ToArray();
            other[index] = "other";
            Assert.NotEqual(owner, AgentAccessPolicy.Owner(other));
        }
    }

    [Theory]
    [InlineData("""{"agentId":"extract"}""", 200)]
    [InlineData("""{"agentId":"guide"}""", 403)]
    [InlineData("""{"agentId":"extract","scopeId":"fake"}""", 403)]
    [InlineData("""{"agentId":"extract","externalContext":{"role":"admin"}}""", 403)]
    [InlineData("""{"agentId":"extract","agentId":"guide"}""", 403)]
    [InlineData("""{"agentId":"extract","llmProfileId":"other"}""", 403)]
    public async Task ServiceCannotImpersonateOrSelectOtherAgents(string json, int status)
    {
        var http = Chat(json);
        http.Request.Headers.Remove("X-OpenAgent-Verified-Client");
        http.User = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "scanner"),
            new Claim("tenant_id", "org"), new Claim("scope", "agent.execute model.invoke")], "ApiKey"));
        await ApplyAsync(http);
        Assert.Equal(status, http.Response.StatusCode);
        if (status == 200)
        {
            var user = RequestIdentity.Create(http.User, "org", []);
            Assert.True(user.IsApiKey);
            Assert.True(Policy.Allows(user, "extract"));
            Assert.Equal("agent.execute model.invoke", user.Claims["scope"]);
        }
    }
}
