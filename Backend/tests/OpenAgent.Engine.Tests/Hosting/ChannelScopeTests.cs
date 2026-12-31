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
using OpenAgent.Engine.Host.Endpoints.Admin.Security;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Host.Security;
using OpenAgent.Engine.Hosting.Authentication;
using OpenAgent.Engine.Hosting.Security;
using OpenAgent.Framework;
using OpenAgent.Framework.Security;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public sealed class ChannelScopeTests
{
    private const string Issuer = "https://sso.example";
    private const string Create = "/api/v1/admin/api-keys";
    private const string BaseScopes = "channel.sso agent.execute model.invoke conversation.read conversation.write";
    private const string Scopes = BaseScopes + " channel.agent:default channel.domain:corp.test";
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
        app.MapGet(Catalog, (HttpContext ctx) =>
        {
            var user = ctx.GetAgentRequest().User;
            return new { user.Roles, user.SsoIdentity, user.UserId };
        }).RequireAuthorization();
        app.MapGet("/api/v1/agent/me", (HttpContext ctx) => ctx.GetAgentRequest().User.Claims).RequireAuthorization();
        await app.StartAsync();
        return app;
    }

    [Fact]
    public async Task ApiKeyScopesBindEmployeeIdentityWithoutStaticRules()
    {
        await using var app = await StartAsync();
        using var admin = app.GetTestClient();
        using var result = await admin.PostAsJsonAsync(Create, new { name = "Worker", scopes = Scopes });
        Assert.Equal(HttpStatusCode.Created, result.StatusCode);
        var body = await result.Content.ReadFromJsonAsync<JsonElement>();
        var key = body.GetProperty("key");
        Assert.Equal("org", key.GetProperty("tenantId").GetString());
        Assert.StartsWith("integration:", key.GetProperty("userId").GetString());
        Assert.Equal("", key.GetProperty("roles").GetString());
        Assert.Equal(Scopes, key.GetProperty("scopes").GetString());
        string location = result.Headers.Location!.ToString();
        // The tenant's key is a singleton: GET returns it in full, plaintext included (the page shows it).
        var detail = await admin.GetFromJsonAsync<JsonElement>(location);
        Assert.Equal(body.GetProperty("plainKey").GetString(), detail.GetProperty("plainKey").GetString());
        Assert.Equal(Scopes, detail.GetProperty("key").GetProperty("scopes").GetString());
        Assert.Equal(body.GetProperty("key").GetProperty("userId").GetString(),
            detail.GetProperty("key").GetProperty("userId").GetString());

        // Platform-wide: the endpoint no longer filters by tenant. A conflicting tenant claim on the
        // request itself is still rejected by TenantIdentityResolver before any endpoint runs.
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/v1/admin/api-keys?tenantId=other")).StatusCode);
        string listing = await admin.GetStringAsync("/api/v1/admin/api-keys");
        Assert.Equal(body.GetProperty("plainKey").GetString(), JsonDocument.Parse(listing).RootElement.GetProperty("plainKey").GetString());

        using var worker = app.GetTestClient();
        worker.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.GetProperty("plainKey").GetString());
        var claims = await worker.GetFromJsonAsync<Dictionary<string, string>>("/api/v1/agent/me");
        Assert.Equal(Scopes, claims!["scope"]);
        Assert.Equal(HttpStatusCode.Forbidden, (await worker.GetAsync(Catalog)).StatusCode);
        worker.DefaultRequestHeaders.Add(AgentAccessPolicy.ContractHeader, AgentAccessPolicy.ChannelContract);
        worker.DefaultRequestHeaders.Add(AgentAccessPolicy.ChannelEmailHeader, "alice@corp.test");
        worker.DefaultRequestHeaders.Add("X-Agent-Id", "default");
        using var catalog = await worker.GetAsync(Catalog);
        Assert.Equal(HttpStatusCode.OK, catalog.StatusCode);
        var employee = await catalog.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("member", Assert.Single(employee.GetProperty("roles").EnumerateArray()).GetString());
        Assert.Equal("alice", employee.GetProperty("ssoIdentity").GetProperty("subject").GetString());
        Assert.Equal(Issuer, employee.GetProperty("ssoIdentity").GetProperty("issuer").GetString());
        Assert.Equal(Assert.Single(catalog.Headers.GetValues(AgentAccessPolicy.ChannelOwnerHeader)),
            employee.GetProperty("userId").GetString());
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
        string keyId = detail.GetProperty("key").GetProperty("apiKeyId").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/v1/admin/api-keys/{keyId}/enabled", new { isEnabled = false })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await worker.GetAsync(Catalog)).StatusCode);
    }

    [Fact]
    public async Task OrdinaryScopesCannotAssertEmployeeIdentity()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync(Create, new { name = "normal" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var key = await response.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new("Bearer", key.GetProperty("plainKey").GetString());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Catalog)).StatusCode);
        client.DefaultRequestHeaders.Add(AgentAccessPolicy.ContractHeader, AgentAccessPolicy.ChannelContract);
        client.DefaultRequestHeaders.Add(AgentAccessPolicy.ChannelEmailHeader, "alice@corp.test");
        client.DefaultRequestHeaders.Add("X-Agent-Id", "default");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Catalog)).StatusCode);
    }

    [Fact]
    public async Task OnlyAdminsCanGrantBoundScopesForVisibleConfiguredAgents()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        foreach (string scopes in new[]
        {
            BaseScopes, BaseScopes + " channel.agent:default", BaseScopes + " channel.domain:corp.test",
            "agent.execute model.invoke channel.agent:default channel.domain:corp.test",
            Scopes + " channel.domain:other.test", Scopes + " channel.agent:other", Scopes + " agent.admin",
            Scopes.Replace("corp.test", "*.corp.test"), Scopes.Replace("corp.test", "corp.test,other.test"),
            Scopes.Replace("default", "hidden"), Scopes.Replace("default", "unconfigured"), Scopes.Replace("default", "unknown")
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Create, new { name = "Worker", scopes })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Create,
            new { name = "Worker", scopes = Scopes, roles = "Admin" })).StatusCode);
        client.DefaultRequestHeaders.Add("X-Member", "true");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Create,
            new { name = "Worker", scopes = Scopes })).StatusCode);
    }
}
