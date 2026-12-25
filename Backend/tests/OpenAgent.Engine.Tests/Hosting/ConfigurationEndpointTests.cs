using OpenAgent.Engine.Hosting;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;
using OpenAgent.Engine.Config;
using OpenAgent.Engine.Host.Endpoints.Admin;
using OpenAgent.Engine.Host.Extensions;
using OpenAgent.Engine.Host.Middleware;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public partial class ConfigurationEndpointTests
{
    [Fact]
    public async Task ImageModel_ProbeUsesModelsEndpointAndSavedKeyWithoutGenerating()
    {
        using var provider = new RecordingProbeHandler();
        await using OwnershipHost host = await OwnershipHost.StartAsync(provider);
        var image = new LlmProviderProfile
        {
            Id = "images", Name = "Images", Format = ApiFormat.OpenAIImages,
            Endpoint = "https://gateway.test:8443/api/v1", ModelId = "image-model", ApiKey = "key"
        };
        using var saved = await host.Client.PutAsJsonAsync("/api/v1/admin/llm/images", image);
        saved.EnsureSuccessStatusCode();
        image.ApiKey = "***";
        image.Endpoint += "/images/generations/";
        using var edited = await host.Client.PutAsJsonAsync("/api/v1/admin/llm/images", image);
        edited.EnsureSuccessStatusCode();
        using var probe = await host.Client.PostAsJsonAsync("/api/v1/admin/llm/test-connection", image);
        probe.EnsureSuccessStatusCode();
        Assert.Equal(HttpMethod.Get, provider.Method);
        Assert.Equal("https://gateway.test:8443/api/v1/models", provider.Url);
        Assert.Equal("key", provider.ApiKey);

        using var wrongDefault = await host.Client.PutAsJsonAsync("/api/v1/admin/agents/support/config",
            new { name = "Support", config = new { openCode = new { defaultLlmProfileId = image.Id } } });
        Assert.Equal(HttpStatusCode.BadRequest, wrongDefault.StatusCode);
        using var wrongInline = await host.Client.PutAsJsonAsync("/api/v1/admin/agents/support/config",
            new { name = "Support", config = new { openCode = new { model = image } } });
        Assert.Equal(HttpStatusCode.BadRequest, wrongInline.StatusCode);
    }

    [Theory]
    [InlineData(ApiFormat.OpenAIImages, ApiFormat.OpenAIImages, "")]
    [InlineData(ApiFormat.OpenAIImages, ApiFormat.OpenAIResponses, "***")]
    [InlineData(ApiFormat.OpenAIChatCompletions, ApiFormat.OpenAIImages, "***")]
    public async Task ImageModel_CannotSendStoredKeyToChangedEndpoint(ApiFormat previous, ApiFormat next, string masked)
    {
        using var provider = new RecordingProbeHandler();
        await using OwnershipHost host = await OwnershipHost.StartAsync(provider);
        var profile = new LlmProviderProfile
        {
            Id = "service", Name = "Service", Format = previous, ContextTokens = 8192,
            Endpoint = "https://first.test/v1", ModelId = "model", ApiKey = "key"
        };
        using var saved = await host.Client.PutAsJsonAsync("/api/v1/admin/llm/service", profile);
        saved.EnsureSuccessStatusCode();
        profile.ApiKey = masked;
        profile.Format = next;
        profile.Endpoint = "https://second.test/v1";
        using var probe = await host.Client.PostAsJsonAsync("/api/v1/admin/llm/test-connection", profile);
        Assert.Equal(HttpStatusCode.BadRequest, probe.StatusCode);
        Assert.Null(provider.Url);
        using var edited = await host.Client.PutAsJsonAsync("/api/v1/admin/llm/service", profile);
        Assert.Equal(HttpStatusCode.BadRequest, edited.StatusCode);
        profile.ApiKey = "new-key";
        using var updated = await host.Client.PutAsJsonAsync("/api/v1/admin/llm/service", profile);
        updated.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task AgentConfig_PublishStatusRoundTripsAndRejectsUnknownValues()
    {
        await using var host = await OwnershipHost.StartAsync();
        const string path = "/api/v1/admin/agents/support";
        var agent = new AgentConfigEntity { AgentId = "support", Name = "Support" };
        foreach (var (status, version) in new[]
        {
            (AgentPublishStatus.Draft, "1"),
            (AgentPublishStatus.PendingReview, "2"),
            (AgentPublishStatus.Published, "3"),
            (AgentPublishStatus.Draft, "4")
        })
        {
            agent.Status = status;
            using var response = await host.Client.PutAsJsonAsync(path + "/config", agent);
            response.EnsureSuccessStatusCode();
            agent = (await response.Content.ReadFromJsonAsync<AgentConfigEntity>())!;
            Assert.Equal(status, agent.Status);
            Assert.Equal(version, agent.CurrentVersion);
            var summary = Assert.Single((await host.Client.GetFromJsonAsync<AgentSummary[]>("/api/v1/admin/agents"))!);
            Assert.Equal((int)status, summary.Status);
            Assert.Equal(version, summary.CurrentVersion);
        }

        agent.Status = (AgentPublishStatus)99;
        using var rejected = await host.Client.PutAsJsonAsync(path + "/config", agent);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var current = (await host.Client.GetFromJsonAsync<AgentConfigEntity>(path))!;
        Assert.Equal(AgentPublishStatus.Draft, current.Status);
        Assert.Equal("4", current.CurrentVersion);
    }

    [Fact]
    public async Task ModelRoutes_PreserveTenantIsolationSecretsAndContextTokensContract()
    {
        var profiles = new Dictionary<(string Tenant, string Id), LlmProviderProfile>();
        var repository = new Mock<ILlmConfigRepository>();
        repository.Setup(value => value.GetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string tenant, string id, CancellationToken _) => profiles.GetValueOrDefault((tenant, id)));
        repository.Setup(value => value.UpsertAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<LlmProviderProfile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string tenant, string id, LlmProviderProfile profile, CancellationToken _) => profiles[(tenant, id)] = profile);
        repository.Setup(value => value.ListAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string tenant, CancellationToken _) => (IReadOnlyList<LlmProviderProfile>)profiles
                .Where(item => item.Key.Tenant == tenant).Select(item => item.Value).ToArray());
        repository.Setup(value => value.DeleteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string tenant, string id, CancellationToken _) => profiles.Remove((tenant, id)));
        var configuration = new ConfigurationService(
            new Mock<IAgentConfigRepository>().Object, repository.Object,
            new FakeRedisConnectionProvider(), Options.Create(new AgentConfigSourceOptions()),
            new ConfigurationSecretResolver(new ConfigurationBuilder().Build()),
            NullLogger<ConfigurationService>.Instance);
        using var provider = new RecordingProbeHandler();
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(configuration);
        builder.Services.AddSingleton<IAgentSecretResolver>(Mock.Of<IAgentSecretResolver>());
        builder.Services.AddConfigurationProbeClient().ConfigurePrimaryHttpMessageHandler(() => provider);
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TenantAuthenticationHandler>("Test", _ => { });
        builder.Services.AddAuthorization();
        await using WebApplication app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseMiddleware<AgentUserContextMiddleware>();
        app.MapConfigurationEndpoints();
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using HttpResponseMessage anonymous = await client.GetAsync("/api/v1/admin/llm");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        client.DefaultRequestHeaders.Add("X-Test-Tenant", "tenant-a");
        var profile = new LlmProviderProfile
        {
            Id = "primary", Name = "Primary", ModelId = "model", Endpoint = "https://model.test/v1",
            ApiKey = "server-secret", ContextTokens = 8192, Modality = ModelModality.Multimodal
        };
        using HttpResponseMessage saved = await client.PutAsJsonAsync("/api/v1/admin/llm/primary", profile);
        saved.EnsureSuccessStatusCode();
        string payload = await saved.Content.ReadAsStringAsync();
        Assert.DoesNotContain("server-secret", payload, StringComparison.Ordinal);
        using JsonDocument json = JsonDocument.Parse(payload);
        Assert.Equal(8192, json.RootElement.GetProperty("contextTokens").GetInt32());
        profile.ApiKey = string.Empty;
        profile.ContextTokens = 16384;
        using HttpResponseMessage edited = await client.PutAsJsonAsync("/api/v1/admin/llm/primary", profile);
        edited.EnsureSuccessStatusCode();
        Assert.NotEqual("server-secret", profiles[("tenant-a", "primary")].ApiKey);
        Assert.Equal(16384, profiles[("tenant-a", "primary")].ContextTokens);
        using HttpResponseMessage tested = await client.PostAsJsonAsync(
            "/api/v1/admin/llm/test-connection", profile);
        tested.EnsureSuccessStatusCode();
        Assert.Equal("server-secret", provider.ApiKey);
        Assert.Equal("https://model.test/v1/models", provider.Url);
        Assert.Equal("application/json", provider.Accept);
        using HttpResponseMessage ragTest = await client.PostAsJsonAsync(
            "/api/v1/admin/rag/test-connection",
            new RagInstanceConfig { ApiEndpoint = "https://rag.test/health", ApiKey = "rag-secret" });
        ragTest.EnsureSuccessStatusCode();
        Assert.Equal("rag-secret", provider.ApiKey);
        Assert.Equal("https://rag.test/health", provider.Url);
        Assert.Equal("application/json", provider.Accept);
        string listed = await client.GetStringAsync("/api/v1/admin/llm");
        Assert.DoesNotContain("server-secret", listed, StringComparison.Ordinal);

        client.DefaultRequestHeaders.Remove("X-Test-Tenant");
        client.DefaultRequestHeaders.Add("X-Test-Tenant", "tenant-b");
        using HttpResponseMessage foreign = await client.GetAsync("/api/v1/admin/llm/primary");
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        client.DefaultRequestHeaders.Remove("X-Test-Tenant");
        client.DefaultRequestHeaders.Add("X-Test-Tenant", "tenant-a");
        using HttpResponseMessage deleted = await client.DeleteAsync("/api/v1/admin/llm/primary");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using HttpResponseMessage removed = await client.GetAsync("/api/v1/admin/llm/primary");
        Assert.Equal(HttpStatusCode.NotFound, removed.StatusCode);
        await app.StopAsync();
    }

    private sealed class RecordingProbeHandler : HttpMessageHandler
    {
        internal HttpMethod? Method { get; private set; }
        internal string? ApiKey { get; private set; }
        internal string? Url { get; private set; }
        internal string? Accept { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            ApiKey = request.Headers.Authorization?.Parameter;
            Url = request.RequestUri?.AbsoluteUri;
            Accept = request.Headers.Accept.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class TenantAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            string? tenant = Request.Headers["X-Test-Tenant"].FirstOrDefault();
            if (tenant == null) return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity([new Claim("sub", "user"), new Claim("tenant_id", tenant)], "Test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "Test")));
        }
    }
}
