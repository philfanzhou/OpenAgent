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
using OpenAgent.Engine.Host.Endpoints.Admin.Security;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Host.Security;
using OpenAgent.Engine.Hosting.Authentication;
using OpenAgent.Engine.Hosting.Security;
using OpenAgent.Framework;
using OpenAgent.Framework.Security;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public sealed class ChannelKeyTests
{
    private const string Issuer = "https://sso.example";
    private const string Create = "/api/v1/admin/api-keys/channel";
    private const string Catalog = "/api/v1/agent/agents";

    private static async Task<WebApplication> StartAsync()
    {
        var admin = new SsoIdentity(Issuer, "admin");
        var roles = new Mock<IRoleAccessStore>();
        roles.Setup(r => r.GetAssignedRoleAsync("org", admin, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AccessRole(AccessRole.AdminId, "Admin"));
        roles.Setup(r => r.FindDeniedAgentsAsync("org", admin, It.IsAny<string[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["hidden"]);
        var agents = new Mock<IAgentConfigProvider>();
        agents.Setup(a => a.ListAgentsAsync("org", It.IsAny<CancellationToken>())).ReturnsAsync([
            new AgentSummary { AgentId = "default", HasEmbeddedModel = true },
            new AgentSummary { AgentId = "hidden", HasEmbeddedModel = true },
            new AgentSummary { AgentId = "unconfigured" }
        ]);
        var employees = new Mock<IChannelUserResolver>();
        employees.Setup(r => r.ResolveAsync("org", Issuer, "alice@corp.test", "default", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChannelUser("org", new SsoIdentity(Issuer, "alice"), "member"));

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var services = builder.Services;
        string database = Guid.NewGuid().ToString();
        services.AddDbContextFactory<OpenAgentDbContext>(o => o.UseInMemoryDatabase(database));
        services.AddSingleton(Mock.Of<IAgentSecretResolver>());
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
            o.EnableApiKey = true;
        });
        services.AddAuthentication("ApiKey")
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>("ApiKey", _ => { });
        services.AddPlatformAdminPolicy();
        var app = builder.Build();
        app.UseAuthentication();
        app.Use(async (http, next) =>
        {
            // Only the admin SSO session is synthetic. Bearer requests go through the database resolver.
            if (!http.Request.Headers.ContainsKey("Authorization"))
                http.User = new(new ClaimsIdentity([new Claim("iss", Issuer), new Claim("tid", "org"),
                    new Claim("sub", http.Request.Headers.ContainsKey("X-Member") ? "member" : "admin")], "Bearer"));
            await next();
        });
        app.UseAuthorization();
        app.UseMiddleware<AgentAccessMiddleware>();
        app.UseMiddleware<AgentUserContextMiddleware>();
        app.MapGroup("/api/v1/admin").RequireAuthorization(PlatformAdminPolicy.Name).MapApiKeyManagementEndpoints();
        app.MapGet(Catalog, (HttpContext ctx) => ctx.GetAgentRequest().User.Roles).RequireAuthorization();
        app.MapGet("/api/v1/agent/me", (HttpContext ctx) => ctx.GetAgentRequest().User.Claims).RequireAuthorization();
        await app.StartAsync();
        return app;
    }

    [Fact]
    public async Task ChannelKeyBindsTenantAgentIssuerAndDomainWithoutStaticRules()
    {
        await using var app = await StartAsync();
        using var admin = app.GetTestClient();
        using var result = await admin.PostAsJsonAsync(Create, new
        {
            allowedDomain = "CORP.test", allowFiles = false, roles = "Admin", scopes = "agent.admin", userId = "override"
        });
        Assert.Equal(HttpStatusCode.Created, result.StatusCode);
        var body = await result.Content.ReadFromJsonAsync<JsonElement>();
        var key = body.GetProperty("key");
        Assert.Equal("org", key.GetProperty("tenantId").GetString());
        Assert.StartsWith("channel-", key.GetProperty("userId").GetString());
        Assert.Equal("", key.GetProperty("roles").GetString());
        Assert.Equal("channel.sso agent.execute model.invoke conversation.read conversation.write", key.GetProperty("scopes").GetString());
        Assert.Equal("corp.test", key.GetProperty("channel").GetProperty("allowedDomain").GetString());
        string location = result.Headers.Location!.ToString();
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(location)).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/v1/admin/api-keys?tenantId=other")).StatusCode);
        string listing = await admin.GetStringAsync("/api/v1/admin/api-keys");
        Assert.DoesNotContain(body.GetProperty("plainKey").GetString()!, listing);
        Assert.Contains("corp.test", listing);

        using var worker = app.GetTestClient();
        worker.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.GetProperty("plainKey").GetString());
        var claims = await worker.GetFromJsonAsync<Dictionary<string, string>>("/api/v1/agent/me");
        Assert.Equal("default", claims![AgentClaimTypes.KeyChannelAgent]);
        Assert.Equal(Issuer, claims[AgentClaimTypes.KeyChannelIssuer]);
        Assert.Equal(HttpStatusCode.Forbidden, (await worker.GetAsync(Catalog)).StatusCode);
        worker.DefaultRequestHeaders.Add(AgentAccessPolicy.ContractHeader, AgentAccessPolicy.ChannelContract);
        worker.DefaultRequestHeaders.Add(AgentAccessPolicy.ChannelEmailHeader, "alice@corp.test");
        worker.DefaultRequestHeaders.Add("X-Agent-Id", "default");
        using var catalog = await worker.GetAsync(Catalog);
        Assert.Equal(HttpStatusCode.OK, catalog.StatusCode);
        Assert.True(catalog.Headers.Contains(AgentAccessPolicy.ChannelOwnerHeader));
        Assert.Equal("member", Assert.Single((await catalog.Content.ReadFromJsonAsync<string[]>())!));
        worker.DefaultRequestHeaders.Add(AgentAccessPolicy.ChannelOwnerHeader, catalog.Headers.GetValues(AgentAccessPolicy.ChannelOwnerHeader));
        Assert.Equal(HttpStatusCode.Forbidden, (await worker.GetAsync("/api/v1/agent/files/sample")).StatusCode);
        worker.DefaultRequestHeaders.Remove(AgentAccessPolicy.ChannelOwnerHeader);
        worker.DefaultRequestHeaders.Remove("X-Agent-Id");
        worker.DefaultRequestHeaders.Add("X-Agent-Id", "other");
        Assert.Equal(HttpStatusCode.Forbidden, (await worker.GetAsync(Catalog)).StatusCode);
        worker.DefaultRequestHeaders.Remove("X-Agent-Id");
        worker.DefaultRequestHeaders.Add("X-Agent-Id", "default");
        worker.DefaultRequestHeaders.Remove(AgentAccessPolicy.ChannelEmailHeader);
        worker.DefaultRequestHeaders.Add(AgentAccessPolicy.ChannelEmailHeader, "alice@other.test");
        Assert.Equal(HttpStatusCode.Forbidden, (await worker.GetAsync(Catalog)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync(location + "/enabled", new { isEnabled = false })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await worker.GetAsync(Catalog)).StatusCode);
    }

    [Fact]
    public async Task OnlyAdminsCanCreateKeysForAccessibleConfiguredAgentsAndExactDomains()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        foreach (string agent in new[] { "hidden", "unconfigured", "unknown" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Create,
                new { agentId = agent, allowedDomain = "corp.test" })).StatusCode);
        foreach (string domain in new[] { "*", "@corp.test", "corp.test,other.test", "" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Create,
                new { allowedDomain = domain })).StatusCode);
        client.DefaultRequestHeaders.Add("X-Member", "true");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Create, new { allowedDomain = "corp.test" })).StatusCode);
    }
}
