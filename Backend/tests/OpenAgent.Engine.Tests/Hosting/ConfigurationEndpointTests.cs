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
    [InlineData(ApiFormat.OpenAIImages, ApiFormat.OpenAIChatCompletions, "***", "https://first.test/v1/images/generations")]
    [InlineData(ApiFormat.OpenAIImages, ApiFormat.OpenAIResponses, "***")]
    [InlineData(ApiFormat.OpenAIChatCompletions, ApiFormat.OpenAIImages, "***")]
    public async Task ImageModel_CannotSendStoredKeyToChangedEndpoint(
        ApiFormat previous, ApiFormat next, string masked, string target = "https://second.test/v1")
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
        profile.Endpoint = target;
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
    public async Task AgentConfig_CreateOnly_RejectsExistingIdWithoutReplacingTheOriginal()
    {
        await using var host = await OwnershipHost.StartAsync();
        const string path = "/api/v1/admin/agents/support";
        var agent = new AgentConfigEntity { Name = "Original", Config = new() { Instructions = "Keep me" } };
        using var first = await host.Client.PutAsJsonAsync(path + "/config?createOnly=true", agent);
        first.EnsureSuccessStatusCode();

        using var duplicate = await host.Client.PutAsJsonAsync(path + "/config?createOnly=true",
            new AgentConfigEntity { Name = "Duplicate" });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        var current = (await host.Client.GetFromJsonAsync<AgentConfigEntity>(path))!;
        Assert.Equal("Original", current.Name);
        Assert.Equal("Keep me", current.Config.Instructions);
        Assert.Equal("1", current.CurrentVersion);

        host.Denied.Add("support");
        using var hidden = await host.Client.PutAsJsonAsync(path + "/config?createOnly=true", agent);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
    }

    [Fact]
    public async Task ModelConfig_CreateOnly_RejectsExistingIdWithoutReplacingTheOriginal()
    {
        await using var host = await OwnershipHost.StartAsync();
        const string path = "/api/v1/admin/llm/primary";
        var profile = new LlmProviderProfile
        {
            Name = "Original", ModelId = "first", Endpoint = "https://model.test", ContextTokens = 4096, ApiKey = "test-secret"
        };
        using var first = await host.Client.PutAsJsonAsync(path + "?createOnly=true", profile);
        first.EnsureSuccessStatusCode();
        Assert.DoesNotContain("test-secret", await first.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        string key = (await host.Llms.GetAsync("tenant-a", "primary"))!.ApiKey;
        Assert.NotEqual("test-secret", key);

        profile.ModelId = "second";
        profile.ApiKey = "new-secret";
        using var duplicate = await host.Client.PutAsJsonAsync(path + "?createOnly=true", profile);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        var current = (await host.Llms.GetAsync("tenant-a", "primary"))!;
        Assert.Equal("first", current.ModelId);
        Assert.Equal(key, current.ApiKey);
        Assert.Equal("first", (await host.Client.GetFromJsonAsync<LlmProviderProfile>(path))!.ModelId);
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
    public void ConfigurationProbes_DoNotRedirectOrShareCookies()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddConfigurationProbeClient();
        using var provider = services.BuildServiceProvider();
        var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(ConfigurationProbeClient.Name);
        while (handler is DelegatingHandler wrapper) handler = wrapper.InnerHandler!;
        var client = Assert.IsType<HttpClientHandler>(handler);
        Assert.False(client.AllowAutoRedirect);
        Assert.False(client.UseCookies);
    }

    [Fact]
    public async Task ModelRoutes_KeylessConnectionCanChangeEndpoint()
    {
        using var provider = new RecordingProbeHandler();
        await using var host = await OwnershipHost.StartAsync(provider);
        var profile = new LlmProviderProfile
        {
            Id = "local", Name = "Local", ModelId = "model", ContextTokens = 8192,
            Endpoint = "https://model.test/v1", ApiKey = ""
        };
        using var saved = await host.Client.PutAsJsonAsync("/api/v1/admin/llm/local", profile);
        saved.EnsureSuccessStatusCode();
        profile.Endpoint = "https://next.test/v1";
        using var tested = await host.Client.PostAsJsonAsync("/api/v1/admin/llm/test-connection", profile);
        tested.EnsureSuccessStatusCode();
        Assert.Null(provider.ApiKey);
        using var edited = await host.Client.PutAsJsonAsync("/api/v1/admin/llm/local", profile);
        edited.EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData("", "https://next.test/v1")]
    [InlineData("***", "https://model.test/other")]
    [InlineData("", "http://model.test/v1")]
    public async Task ModelRoutes_ChangeOfEndpointRequiresAnExplicitKey(string placeholder, string next)
    {
        using var provider = new RecordingProbeHandler();
        await using var host = await OwnershipHost.StartAsync(provider);
        const string path = "/api/v1/admin/llm/primary";
        const string probe = "/api/v1/admin/llm/test-connection";
        var profile = new LlmProviderProfile
        {
            Id = "primary", Name = "Primary", ModelId = "model", ContextTokens = 8192,
            Endpoint = "https://model.test/v1", ApiKey = "original"
        };
        using var saved = await host.Client.PutAsJsonAsync(path, profile);
        saved.EnsureSuccessStatusCode();

        profile.ApiKey = placeholder;
        profile.Endpoint = next;
        using var rejectedProbe = await host.Client.PostAsJsonAsync(probe, profile);
        Assert.Equal(HttpStatusCode.BadRequest, rejectedProbe.StatusCode);
        Assert.Null(provider.Url);
        using var rejectedSave = await host.Client.PutAsJsonAsync(path, profile);
        Assert.Equal(HttpStatusCode.BadRequest, rejectedSave.StatusCode);

        profile.Endpoint = "https://model.test/v1/";
        using var unchanged = await host.Client.PostAsJsonAsync(probe, profile);
        unchanged.EnsureSuccessStatusCode();
        Assert.Equal("original", provider.ApiKey);

        profile.Endpoint = next;
        profile.ApiKey = "replacement";
        using var changed = await host.Client.PutAsJsonAsync(path, profile);
        changed.EnsureSuccessStatusCode();
        profile.ApiKey = "";
        using var tested = await host.Client.PostAsJsonAsync(probe, profile);
        tested.EnsureSuccessStatusCode();
        Assert.Equal("replacement", provider.ApiKey);
    }

    [Theory]
    [InlineData("")]
    [InlineData("***")]
    public async Task AgentRoutes_KeepInlineKeyOnlyForSameEndpoint(string placeholder)
    {
        await using var host = await OwnershipHost.StartAsync();
        const string path = "/api/v1/admin/agents/support/config";
        var model = new OpenCodeModelConfig
        {
            ModelId = "model", Endpoint = "https://first.test/v1", ContextTokens = 8192, ApiKey = "original"
        };
        var agent = new { name = "Support", config = new { openCode = new { model } } };
        using var created = await host.Client.PutAsJsonAsync(path, agent);
        created.EnsureSuccessStatusCode();
        var before = (await host.Agents.GetAsync("tenant-a", "support"))!.Config.OpenCode.Model!.ApiKey;
        model.ApiKey = placeholder;
        using var edited = await host.Client.PutAsJsonAsync(path, agent);
        edited.EnsureSuccessStatusCode();
        Assert.Equal(before, (await host.Agents.GetAsync("tenant-a", "support"))!.Config.OpenCode.Model!.ApiKey);

        model.Endpoint = "https://next.test/v1";
        using var rejected = await host.Client.PutAsJsonAsync(path, agent);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal("https://first.test/v1", (await host.Agents.GetAsync("tenant-a", "support"))!.Config.OpenCode.Model!.Endpoint);
        model.ApiKey = "replacement";
        using var rotated = await host.Client.PutAsJsonAsync(path, agent);
        rotated.EnsureSuccessStatusCode();
        Assert.NotEqual(before, (await host.Agents.GetAsync("tenant-a", "support"))!.Config.OpenCode.Model!.ApiKey);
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

    [Fact]
    public async Task AgentRoutes_RejectUnknownInlineModelModality()
    {
        await using var host = await OwnershipHost.StartAsync();
        var model = new OpenCodeModelConfig
        {
            ModelId = "vision", Endpoint = "https://model.test/v1", ContextTokens = 8192,
            Modality = (ModelModality)99
        };
        Assert.False(OpenAgent.Engine.Redis.ModelConfigValidation.IsValid(model));
        using var response = await host.Client.PutAsJsonAsync("/api/v1/admin/agents/support/config",
            new { name = "Support", config = new { openCode = new { model } } });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(await host.Agents.GetAsync("tenant-a", "support"));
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
