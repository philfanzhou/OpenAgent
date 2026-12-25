extern alias RouterHost;

using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Host.Extensions;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Hosting;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public sealed class WorkspaceContractTests
{
    private const string Tenant = "workspace";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BasicLogin_ThroughRouter_ExposesIdentityPermissionsAndModelChoices(bool canManage)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Authentication:Mode"] = "Basic",
            ["Authentication:AllowDevelopmentAnonymous"] = "false",
            ["Authentication:BasicTenantId"] = Tenant,
            ["Authentication:BasicPassword"] = "workspace-password",
            ["RouterSettings:IntentRecognition:Enabled"] = "false"
        };
        await using WebApplication engine = await StartEngineAsync(settings, canManage);
        await using var router = new WebApplicationFactory<RouterHost::Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(Environments.Production);
            builder.ConfigureAppConfiguration((_, configuration) => configuration
                .AddInMemoryCollection(settings)
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["RouterSettings:Routing:EngineEndpoint"] = engine.Urls.Single()
                }));
        });
        using HttpClient client = router.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String("test:workspace-password"u8));

        // Read the wire representation independently of the server's DTO names and defaults.
        JsonElement me = await GetWorkspaceJsonAsync(client, "me");
        Assert.True(me.GetProperty("isAuthenticated").GetBoolean());
        Assert.Equal("test", me.GetProperty("userId").GetString());
        Assert.Equal("test", me.GetProperty("username").GetString());
        Assert.Equal(Tenant, me.GetProperty("tenantId").GetString());
        Assert.Equal(canManage ? "Admin" : "Reader", Assert.Single(me.GetProperty("roles").EnumerateArray()).GetString());
        Assert.Equal(JsonValueKind.Array, me.GetProperty("groups").ValueKind);
        Assert.Equal(JsonValueKind.Array, me.GetProperty("audience").ValueKind);
        Assert.Equal(canManage, me.GetProperty("canManageSettings").GetBoolean());
        Assert.Equal(canManage, me.GetProperty("canManageAgentRoles").GetBoolean());
        Assert.Equal("admin", me.GetProperty("initialAdministrator").GetString());

        JsonElement agents = await GetWorkspaceJsonAsync(client, "agents");
        JsonElement agent = Assert.Single(agents.EnumerateArray());
        Assert.Equal("default", agent.GetProperty("agentId").GetString());
        Assert.True(agent.GetProperty("hasEmbeddedModel").GetBoolean());
        Assert.Equal("profile-1", agent.GetProperty("defaultLlmProfileId").GetString());

        JsonElement choices = await GetWorkspaceJsonAsync(client, "models");
        JsonElement model = Assert.Single(choices.GetProperty("models").EnumerateArray());
        Assert.Equal("profile-1", model.GetProperty("id").GetString());
        Assert.Equal("Chat model", model.GetProperty("name").GetString());
        Assert.Equal("model-1", model.GetProperty("modelId").GetString());
        Assert.Equal(8192, model.GetProperty("contextTokens").GetInt32());
        Assert.False(model.TryGetProperty("endpoint", out _));
        Assert.False(model.TryGetProperty("apiKey", out _));
    }

    private static async Task<JsonElement> GetWorkspaceJsonAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync("/api/v1/agent/" + path);
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<WebApplication> StartEngineAsync(
        IReadOnlyDictionary<string, string?> settings, bool canManage)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddAgentHost(builder.Configuration, options =>
        {
            options.EnableCors = false;
            options.EnableSwagger = false;
            options.EnableHealthChecks = false;
            options.EnableOpenTelemetry = false;
        });

        var roles = new Mock<IRoleAccessStore>(MockBehavior.Strict);
        SsoIdentity basic = new("urn:openagent:basic", "test");
        AccessRole role = canManage ? new(AccessRole.AdminId, "Admin") : new(Guid.NewGuid(), "Reader");
        roles.Setup(store => store.RegisterUserAsync(Tenant, basic, "test", null, "test", It.IsAny<CancellationToken>()))
            .ReturnsAsync(role);
        roles.Setup(store => store.GetInitialAdministratorAsync(Tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync("admin");
        roles.Setup(store => store.FindDeniedAgentsAsync(Tenant, basic, It.IsAny<string[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        builder.Services.AddSingleton(roles.Object);

        var agents = new Mock<IAgentConfigProvider>(MockBehavior.Strict);
        agents.Setup(provider => provider.ListAgentsAsync(Tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AgentSummary { AgentId = "default", HasEmbeddedModel = true, DefaultLlmProfileId = "profile-1" }]);
        builder.Services.AddSingleton(agents.Object);
        var models = new Mock<IModelCatalog>(MockBehavior.Strict);
        models.Setup(catalog => catalog.ListAsync(Tenant,
            It.Is<IAgentUserContext>(user => user.UserId == "test"), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ModelChoice("profile-1", "Chat model", "model-1", 8192)]);
        builder.Services.AddSingleton(models.Object);

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseMiddleware<AgentUserContextMiddleware>();
        app.MapAgentEndpoints();
        await app.StartAsync();
        return app;
    }
}
