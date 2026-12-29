using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using OpenAgent.Engine.Config;
using OpenAgent.Engine.Host.Endpoints.Admin.Runtime;
using OpenAgent.Engine.Host.Extensions;
using OpenAgent.Contracts.Responses;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OpenAgent.Engine.Host.Endpoints.Admin.Mcp;
using OpenAgent.Engine.Tests.TestDoubles;
using Microsoft.AspNetCore.Http;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Host.Security;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public partial class ConfigurationEndpointTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuiltInRuntimes_RejectMutation_AndDiagnosticsOmitInternalData(bool enablePi)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var repository = new Mock<IRuntimeProfileRepository>(MockBehavior.Strict);
        repository.Setup(item => item.ListAsync("t", It.IsAny<CancellationToken>())).ReturnsAsync([]);
        repository.Setup(item => item.SaveAsync("t", It.Is<RuntimeProfile>(profile => profile.Id == "custom"),
            It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, RuntimeProfile _, bool createOnly, CancellationToken _) => !createOnly);
        builder.Services.AddSingleton(repository.Object);
        if (enablePi)
        {
            var configured = new Mock<OpenAgent.Contracts.Runtime.IConfiguredRuntimeProfiles>();
            configured.Setup(item => item.ListForTenant("t")).Returns([RuntimeProfile.Pi()]);
            builder.Services.AddSingleton(configured.Object);
        }
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TenantAuthenticationHandler>("Test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddHealthChecks().AddCheck("database", () =>
            HealthCheckResult.Degraded("internal", data: new Dictionary<string, object> { ["count"] = 4 }));
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseMiddleware<AgentUserContextMiddleware>();
        app.MapRuntimeEndpoints();
        app.MapAgentEndpoints();
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/agent/current-roles")).StatusCode);
        const string report = "/api/v1/agent/health-report";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(report)).StatusCode);
        client.DefaultRequestHeaders.Add("X-Test-Tenant", "t");
        var health = await client.GetFromJsonAsync<HealthReportResponse>(report);
        var entry = Assert.Single(health!.Items);
        Assert.Equal("Degraded", entry.Status);
        Assert.Null(entry.Detail);
        Assert.Empty(entry.Data);
        const string root = "/api/v1/admin/runtimes";
        var profiles = await client.GetFromJsonAsync<RuntimeProfile[]>(root);
        Assert.Equal(enablePi ? new[] { "OpenCode", "Pi" } : ["OpenCode"], profiles!.Select(item => item.Name));
        var custom = new RuntimeProfile { Name = "Custom" };
        using var duplicate = await client.PutAsJsonAsync(root + "/custom?createOnly=true", custom);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        using var edit = await client.PutAsJsonAsync(root + "/custom", custom);
        edit.EnsureSuccessStatusCode();
        foreach (var profile in new[] { RuntimeProfile.OpenCode(), RuntimeProfile.Pi() })
        {
            string url = $"{root}/{profile.Id}";
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(url, profile)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.DeleteAsync(url)).StatusCode);
        }
    }

    [Theory]
    [InlineData(true, false, "GET")]
    [InlineData(false, true, "GET")]
    [InlineData(true, false, "PUT")]
    [InlineData(false, true, "PUT")]
    [InlineData(true, false, "DELETE")]
    [InlineData(true, false, "POST")]
    public async Task ConfigurationAccess_UsesLocalAssignmentRegardlessOfTokenRole(bool tokenAdmin, bool localAdmin, string method)
    {
        SsoIdentity identity = new("https://identity.example", "subject");
        var roles = new Mock<IRoleAccessStore>();
        roles.Setup(store => store.GetAssignedRoleAsync("t", identity, It.IsAny<CancellationToken>())).ReturnsAsync(new AccessRole(localAdmin ? AccessRole.AdminId : Guid.NewGuid(), "Admin"));
        var services = new ServiceCollection().AddLogging().AddSingleton(roles.Object);
        services.AddPlatformAdminPolicy();
        await using var provider = services.BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Path = "/api/v1/admin/llm/primary";
        context.Request.Method = method;
        var principal = new ClaimsIdentity([new Claim("iss", identity.Issuer),
            new Claim("sub", identity.Subject), new Claim("tid", "t")], "Bearer");
        if (tokenAdmin) principal.AddClaim(new Claim(ClaimTypes.Role, "Admin"));
        context.User = new ClaimsPrincipal(principal);
        var auth = provider.GetRequiredService<IAuthorizationService>();
        var result = await auth.AuthorizeAsync(context.User, context, PlatformAdminPolicy.Name);
        Assert.Equal(localAdmin, result.Succeeded);
        roles.Verify(store => store.GetAssignedRoleAsync("t", identity, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Settings_NonAdminCannotReadOrWriteConfiguration()
    {
        var roles = new Mock<IRoleAccessStore>();
        roles.Setup(x => x.FindDeniedAgentsAsync("t", null, It.IsAny<string[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, SsoIdentity? _, string[] ids, CancellationToken _) =>
                ids.Where(id => id == "hidden").ToArray());
        var agents = new Mock<IAgentConfigProvider>();
        agents.Setup(x => x.ListAgentsAsync("t", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AgentSummary { AgentId = "allowed" }, new AgentSummary { AgentId = "hidden" }]);
        var repo = new Mock<IAgentConfigRepository>();
        repo.Setup(x => x.ListAsync("t", It.IsAny<CancellationToken>())).ReturnsAsync(
            new[] { "allowed", "hidden" }.Select(id => new AgentConfigEntity
            {
                TenantId = "t", AgentId = id, Config = new AgentConfig { Mcp = new() { EnabledServerIds = [id] } }
            }).ToArray());
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(roles.Object);
        builder.Services.AddSingleton(agents.Object);
        builder.Services.AddSingleton(repo.Object);
        var mcp = new InMemoryMcpConfigRepository();
        foreach (string name in new[] { "allowed", "hidden", "common", "explicit" })
            mcp.Seed("t", new McpServerConfig { Name = name, Url = "https://example.test", AgentIds = name == "explicit" ? ["allowed"] : null });
        builder.Services.AddSingleton<IMcpConfigRepository>(mcp);
        builder.Services.AddSingleton(new ResourceOwnership(repo.Object, mcp, new InMemorySkillCatalogStore()));
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TenantAuthenticationHandler>("Test", _ => { });
        builder.Services.AddPlatformAdminPolicy();
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseMiddleware<AgentUserContextMiddleware>();
        var group = app.MapGroup("/api/v1/admin").RequireAuthorization(PlatformAdminPolicy.Name);
        group.MapGet("/agents", () => "unfiltered");
        group.MapGet("/skills/{id}/source", (string id) => id);
        group.MapGet("/llm", () => "unfiltered");
        group.MapGet("/runtimes", () => "unfiltered");
        group.MapGet("/agents/{agentId}", (string agentId) => agentId);
        group.MapGet("/rag", (string agentId) => agentId);
        group.MapMcpConfigurationEndpoints();
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single() + "/api/v1/admin/") };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("agents")).StatusCode);
        client.DefaultRequestHeaders.Add("X-Test-Tenant", "t");
        foreach (string path in new[] { "agents", "agents/allowed", "agents/hidden", "rag?agentId=hidden", "mcp", "mcp/allowed/tools", "skills/sample/source", "llm", "runtimes" })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync("mcp/allowed")).StatusCode);
    }
}
