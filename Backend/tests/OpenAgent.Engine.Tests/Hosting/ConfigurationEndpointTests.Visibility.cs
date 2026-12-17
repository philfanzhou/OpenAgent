using OpenAgent.Engine.Config;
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
    [Fact]
    public async Task Settings_FilterListsAndDirectReferences_AndProtectWrites()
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
        builder.Services.AddAuthorization();
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseMiddleware<AgentUserContextMiddleware>();
        var group = app.MapGroup("/api/v1/admin").RequireAuthorization().AddEndpointFilter<SettingsAccessFilter>();
        group.MapGet("/agents", () => "unfiltered");
        group.MapGet("/agents/{agentId}", (string agentId) => agentId);
        group.MapGet("/rag", (string agentId) => agentId);
        group.MapMcpConfigurationEndpoints();
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single() + "/api/v1/admin/") };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("agents")).StatusCode);
        client.DefaultRequestHeaders.Add("X-Test-Tenant", "t");
        Assert.Equal("allowed", Assert.Single((await client.GetFromJsonAsync<AgentSummary[]>("agents"))!).AgentId);
        Assert.Equal(["allowed", "common", "explicit"],
            (await client.GetFromJsonAsync<McpServerConfig[]>("mcp"))!.Select(item => item.Name));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("agents/allowed")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("agents/hidden")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("rag?agentId=hidden")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("mcp/hidden/tools")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync("mcp/allowed")).StatusCode);
    }
}
