using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Config;
using OpenAgent.Engine.Host.Endpoints;
using OpenAgent.Engine.Host.Endpoints.Admin.Security;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Host.Security;
using OpenAgent.Engine.Hosting.Authentication;
using OpenAgent.Engine.Hosting.Security;
using OpenAgent.Framework;
using OpenAgent.Framework.Security;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>
/// The platform has one API key. A request names the SSO user it is made for and then runs as that
/// user: their tenant, their own id, and the ordinary per-user agent policy.
/// </summary>
public sealed class OnBehalfOfTests
{
    private const string Issuer = "https://sso.example";
    private const string Header = AgentAccessPolicy.OnBehalfOfHeader;
    private const string Catalog = "/api/v1/agent/agents";
    private static readonly SsoIdentity Alice = new(Issuer, "alice");

    private static async Task<(WebApplication App, string PlainKey)> StartAsync()
    {
        var roles = new Mock<IRoleAccessStore>();
        roles.Setup(r => r.GetAssignedRoleAsync("org", new SsoIdentity(Issuer, "admin"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AccessRole(AccessRole.AdminId, "Admin"));
        // "hidden" is restricted to a role alice does not hold; everything else is open to her.
        roles.Setup(r => r.FindDeniedAgentsAsync("org", It.IsAny<SsoIdentity?>(), It.IsAny<string[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, SsoIdentity? who, string[] agents, CancellationToken _) =>
                who == Alice && agents.Contains("hidden") ? ["hidden"] : []);
        var agents = new Mock<IAgentConfigProvider>();
        agents.Setup(a => a.ListAgentsAsync("org", It.IsAny<CancellationToken>())).ReturnsAsync([
            new AgentSummary { AgentId = "default", HasEmbeddedModel = true },
            new AgentSummary { AgentId = "hidden", HasEmbeddedModel = true }
        ]);
        var employees = new Mock<IChannelUserResolver>();
        employees.Setup(r => r.ResolveLoginAsync("alice", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChannelUser("org", Alice, "member"));

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var services = builder.Services;
        string database = Guid.NewGuid().ToString();
        services.AddDbContextFactory<OpenAgentDbContext>(o => o.UseInMemoryDatabase(database));
        services.AddSingleton<IAgentSecretResolver>(new ConfigurationSecretResolver(builder.Configuration));
        services.AddSingleton<IApiKeyManagementStore, EfApiKeyManagementStore>();
        services.AddSingleton<IThirdPartyApiKeyIdentityResolver, EfThirdPartyApiKeyIdentityResolver>();
        services.AddSingleton(agents.Object);
        services.AddSingleton(roles.Object);
        services.AddSingleton(employees.Object);
        services.AddSingleton(new AgentAccessPolicy());
        services.Configure<AgentAuthenticationOptions>(o =>
        {
            o.Mode = AgentAuthenticationMode.JwtBearer;
            o.Authority = Issuer;
        });
        services.AddAuthentication("ApiKey")
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>("ApiKey", _ => { });
        services.AddPlatformAdminPolicy();
        var app = builder.Build();
        app.UseAuthentication();
        app.Use(async (http, next) =>
        {
            // Only the admin SSO session is synthetic; the key goes through the database resolver.
            if (!http.Request.Headers.ContainsKey("Authorization"))
                http.User = new(new ClaimsIdentity([new Claim("iss", Issuer), new Claim("tid", "org"),
                    new Claim("sub", "admin")], "Bearer"));
            await next();
        });
        app.UseAuthorization();
        app.UseMiddleware<AgentAccessMiddleware>();
        app.UseMiddleware<AgentUserContextMiddleware>();
        app.MapGroup("/api/v1/admin").RequireAuthorization(PlatformAdminPolicy.Name).MapApiKeyManagementEndpoints();
        app.MapGet(Catalog, async (HttpContext ctx, IRoleAccessStore store, IAgentConfigProvider catalog) =>
            await AgentAccess.FilterAsync(ctx, store, await catalog.ListAgentsAsync("org", ctx.RequestAborted), ctx.RequestAborted))
            .RequireAuthorization();
        app.MapGet("/api/v1/agent/me", (HttpContext ctx) =>
        {
            var user = ctx.GetAgentRequest().User;
            return new { user.TenantId, user.UserId, user.Username, user.Roles, user.SsoIdentity, user.Claims };
        }).RequireAuthorization();
        await app.StartAsync();

        using var admin = app.GetTestClient();
        var created = await admin.PostAsJsonAsync("/api/v1/admin/api-keys", new { name = "platform" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        string plain = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("plainKey").GetString()!;
        return (app, plain);
    }

    private static HttpClient Client(WebApplication app, string plain)
    {
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", plain);
        return client;
    }

    [Fact]
    public async Task WithoutTheHeaderTheKeyStaysItsOwnIntegrationIdentity()
    {
        var (app, plain) = await StartAsync();
        using HttpClient key = Client(app, plain);
        var me = await key.GetFromJsonAsync<JsonElement>("/api/v1/agent/me");
        Assert.Equal("org", me.GetProperty("tenantId").GetString());
        Assert.StartsWith("integration:", me.GetProperty("userId").GetString());
        Assert.False(me.GetProperty("claims").TryGetProperty("oa.actor", out _));
        Assert.Equal(2, (await key.GetFromJsonAsync<JsonElement>(Catalog)).GetArrayLength());
    }

    [Fact]
    public async Task WithTheHeaderTheRequestRunsAsTheNamedUser_WithTheirTenantAndAgentPolicy()
    {
        var (app, plain) = await StartAsync();
        using HttpClient key = Client(app, plain);
        key.DefaultRequestHeaders.Add(Header, "alice");

        var me = await key.GetFromJsonAsync<JsonElement>("/api/v1/agent/me");
        Assert.Equal("org", me.GetProperty("tenantId").GetString());
        Assert.Equal("alice", me.GetProperty("userId").GetString());
        Assert.Equal("alice", me.GetProperty("username").GetString());
        Assert.Equal(new[] { "member" }, me.GetProperty("roles").EnumerateArray().Select(r => r.GetString()).ToArray());
        Assert.Equal(Issuer, me.GetProperty("ssoIdentity").GetProperty("issuer").GetString());
        var claims = me.GetProperty("claims");
        Assert.Equal("alice", claims.GetProperty("oa.subject").GetString());
        Assert.StartsWith("integration:", claims.GetProperty("oa.actor").GetString());
        Assert.Contains("agent.execute", claims.GetProperty("scope").GetString());

        // The per-user agent policy applies exactly as if alice had signed in herself.
        string?[] visible = (await key.GetFromJsonAsync<JsonElement>(Catalog)).EnumerateArray()
            .Select(a => a.GetProperty("agentId").GetString()).ToArray();
        Assert.Collection(visible, id => Assert.Equal("default", id));
        // …and without the header the key is not filtered by her role.
        key.DefaultRequestHeaders.Remove(Header);
        Assert.Equal(2, (await key.GetFromJsonAsync<JsonElement>(Catalog)).GetArrayLength());
    }

    [Fact]
    public async Task UnknownOrMalformedLoginIsRejected()
    {
        var (app, plain) = await StartAsync();
        using HttpClient key = Client(app, plain);
        foreach (string bad in new[] { "nobody", "  ", "alice smith", "domain\\alice;admin", new string('a', 129) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agent/me");
            request.Headers.TryAddWithoutValidation(Header, bad);
            using HttpResponseMessage response = await key.SendAsync(request);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
        // A duplicated header is never folded into one value.
        using var twice = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agent/me");
        twice.Headers.TryAddWithoutValidation(Header, "alice");
        twice.Headers.TryAddWithoutValidation(Header, "alice");
        Assert.Equal(HttpStatusCode.Forbidden, (await key.SendAsync(twice)).StatusCode);
    }

    [Fact]
    public async Task OnlyTheApiKeyMaySpeakForAUser()
    {
        var (app, _) = await StartAsync();
        using var sso = app.GetTestClient();   // the synthetic admin session, no Authorization header
        sso.DefaultRequestHeaders.Add(Header, "alice");
        Assert.Equal(HttpStatusCode.Forbidden, (await sso.GetAsync("/api/v1/agent/me")).StatusCode);
    }
}
