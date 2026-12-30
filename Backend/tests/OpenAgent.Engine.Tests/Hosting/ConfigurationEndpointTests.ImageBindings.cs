using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public partial class ConfigurationEndpointTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AgentRoutes_ImageBindingsSurviveSaveAndReadWithoutCredentials(bool inlineChat)
    {
        await using OwnershipHost host = await OwnershipHost.StartAsync();
        host.Llms.Seed("tenant-a", "chat");
        using HttpResponseMessage profile = await host.Client.PutAsJsonAsync("/api/v1/admin/llm/art", new
        {
            name = "Art", modelId = "vendor-image", format = "OpenAIImages",
            endpoint = "https://images.test/v1", apiKey = "image-secret"
        });
        profile.EnsureSuccessStatusCode();
        Assert.DoesNotContain("image-secret", await profile.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        string reopened = await host.Client.GetStringAsync("/api/v1/admin/llm/art");
        Assert.DoesNotContain("image-secret", reopened, StringComparison.Ordinal);
        using JsonDocument image = JsonDocument.Parse(reopened);
        Assert.Equal("OpenAIImages", image.RootElement.GetProperty("format").GetString());
        Assert.Equal(string.Empty, image.RootElement.GetProperty("apiKey").GetString());

        string[] sizes = ["512x512", "1024x1024"];
        var openCode = new
        {
            defaultLlmProfileId = inlineChat ? null : "chat",
            model = inlineChat ? new OpenCodeModelConfig
            {
                ModelId = "chat", Endpoint = "https://chat.test/v1", ApiKey = "chat-secret", ContextTokens = 8192
            } : null,
            imageModels = new[] { new { profileId = "art", sizes } }
        };
        using HttpResponseMessage saved = await host.Client.PutAsJsonAsync("/api/v1/admin/agents/support/config",
            new { name = "Support", config = new { openCode } });
        saved.EnsureSuccessStatusCode();
        foreach (string payload in new[]
        {
            await saved.Content.ReadAsStringAsync(),
            await host.Client.GetStringAsync("/api/v1/admin/agents/support")
        })
        {
            Assert.DoesNotContain("image-secret", payload, StringComparison.Ordinal);
            Assert.DoesNotContain("chat-secret", payload, StringComparison.Ordinal);
            using JsonDocument response = JsonDocument.Parse(payload);
            JsonElement config = response.RootElement.GetProperty("config").GetProperty("openCode");
            JsonElement binding = Assert.Single(config.GetProperty("imageModels").EnumerateArray());
            Assert.Equal("art", binding.GetProperty("profileId").GetString());
            Assert.Equal(sizes, binding.GetProperty("sizes").Deserialize<string[]>());
            if (inlineChat)
                Assert.Equal("chat", config.GetProperty("model").GetProperty("modelId").GetString());
            else
                Assert.Equal("chat", config.GetProperty("defaultLlmProfileId").GetString());
        }
    }

    [Fact]
    public async Task AgentRoutes_PreserveOmittedImageBindingsAndAllowExplicitRemoval()
    {
        await using OwnershipHost host = await OwnershipHost.StartAsync();
        host.Agents.Seed("tenant-a", "support", config =>
            config.OpenCode.ImageModels = [new() { ProfileId = "art" }]);
        const string agent = "/api/v1/admin/agents/support";
        using HttpResponseMessage edited = await host.Client.PutAsJsonAsync(agent + "/config",
            new { name = "Renamed", config = new { openCode = new { } } });
        edited.EnsureSuccessStatusCode();
        AgentConfigEntity? current = await host.Client.GetFromJsonAsync<AgentConfigEntity>(agent);
        Assert.NotNull(current);
        Assert.Equal("Renamed", current.Name);
        Assert.Equal("art", Assert.Single(current.Config.OpenCode.ImageModels!).ProfileId);

        current.Config.OpenCode.ImageModels = [];
        using HttpResponseMessage cleared = await host.Client.PutAsJsonAsync(agent + "/config", current);
        cleared.EnsureSuccessStatusCode();
        AgentConfigEntity? reopened = await host.Client.GetFromJsonAsync<AgentConfigEntity>(agent);
        Assert.NotNull(reopened);
        Assert.Empty(reopened.Config.OpenCode.ImageModels!);
    }

    [Theory]
    [InlineData("missing", "512x512", false)]
    [InlineData("foreign", "512x512", false)]
    [InlineData("chat", "512x512", false)]
    [InlineData("art", "512x0", false)]
    [InlineData("art", "4097x512", false)]
    [InlineData("art", "512x512", true)]
    public async Task AgentRoutes_RejectInvalidImageBindingsBeforeSaving(string profileId, string size, bool duplicate)
    {
        await using OwnershipHost host = await OwnershipHost.StartAsync();
        host.Llms.Seed("tenant-a", "chat");
        host.Llms.Seed(new LlmProviderProfile
        {
            TenantId = "tenant-a", Id = "art", ModelId = "vendor-image",
            Name = "Art", Endpoint = "https://images.test/v1", Format = ApiFormat.OpenAIImages
        });
        host.Llms.Seed(new LlmProviderProfile
        {
            TenantId = "tenant-b", Id = "foreign", ModelId = "other-image",
            Name = "Foreign", Endpoint = "https://images.test/v1", Format = ApiFormat.OpenAIImages
        });
        var binding = new { profileId, sizes = new[] { size } };
        var openCode = new { imageModels = duplicate ? new[] { binding, binding } : new[] { binding } };
        using HttpResponseMessage response = await host.Client.PutAsJsonAsync("/api/v1/admin/agents/support/config",
            new { name = "Support", config = new { openCode } });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(await host.Agents.GetAsync("tenant-a", "support"));
    }
}
