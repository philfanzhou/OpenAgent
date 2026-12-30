using System.Text.Json;
using Microsoft.Extensions.Options;
using Moq;
using OpenAgent.Capabilities.Files.Requests;
using OpenAgent.Capabilities.Files.Services;
using OpenAgent.Capabilities.Files.Tools.Images;
using OpenAgent.Capabilities.Security;
using OpenAgent.Capabilities.Tests.TestDoubles;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Models;
using OpenAgent.Contracts.Security;
using SkiaSharp;
using Xunit;

namespace OpenAgent.Capabilities.Tests.Images;

public sealed class ImageGenerationTests
{
    private readonly AgentUserContext _user = new() { UserId = "user", TenantId = "tenant" };
    private readonly AgentConfigEntity _agent = new()
    {
        AgentId = "agent", TenantId = "tenant",
        Config = new()
        {
            TenantId = "tenant",
            OpenCode = new()
            {
                ImageModels = [
                    new() { ProfileId = "art", Sizes = ["128x128", "256x256"] },
                    new() { ProfileId = "other", Sizes = ["256x256"] }
                ]
            }
        }
    };
    private readonly List<LlmProviderProfile> _profiles = [Profile("other"), Profile("art")];
    private readonly Mock<IAgentSecretResolver> _secrets = new(MockBehavior.Strict);
    private readonly Mock<IImageGenerationProvider> _provider = new(MockBehavior.Strict);
    private readonly HashSet<string> _allowed = ["art/model-art", "other/model-other"];
    private readonly FileAssetExecutionContext _context = new();
    private readonly ImageGenerationCapabilitySource _source;
    private readonly IFileAssetService _files;

    public ImageGenerationTests()
    {
        var assets = Options.Create(new FileAssetOptions { Enabled = true });
        _context.Set(new() { TenantId = "tenant", UserId = "user", ConversationId = "chat", TraceId = "trace", AgentId = "agent" });
        _files = new FileAssetService(new RecordingFileAssetRepository(), new RecordingFileObjectStore(), assets);
        Mock<IAgentConfigRepository> agents = new(MockBehavior.Strict);
        agents.Setup(a => a.GetAsync("tenant", "agent", default)).ReturnsAsync(_agent);
        Mock<ILlmConfigRepository> catalog = new(MockBehavior.Strict);
        catalog.Setup(c => c.ListAsync("tenant", default)).ReturnsAsync(_profiles);
        catalog.Setup(c => c.GetAsync("tenant", It.IsAny<string>(), default))
            .ReturnsAsync((string _, string id, CancellationToken _) => _profiles.Find(p => p.Id == id));
        _secrets.Setup(c => c.ResolveAsync("tenant", "protected-secret", default)).ReturnsAsync("resolved-secret");
        Mock<IAgentAuthorizationService> authorization = new(MockBehavior.Strict);
        authorization.Setup(a => a.IsAuthorizedAsync(It.Is<AgentAuthorizationRequest>(r =>
                r.AgentId == "agent" && r.ResourceType == AgentResourceType.Model && r.Action == "invoke"), _user, default))
            .ReturnsAsync((AgentAuthorizationRequest request, IAgentUserContext _, CancellationToken _) =>
                _allowed.Contains(request.ResourceId));
        _provider.SetupGet(p => p.Format).Returns(ApiFormat.OpenAIImages);
        _provider.Setup(p => p.IsValidEndpoint(It.IsAny<string>())).Returns(true);
        var resolver = new ImageModelResolver(authorization.Object, [_provider.Object], _secrets.Object, catalog.Object, agents.Object);
        _source = new(assets, _context, resolver, _files);
    }

    private static LlmProviderProfile Profile(string id, string key = "protected-secret") => new()
    {
        TenantId = "tenant", Id = id, ModelId = $"model-{id}", ApiKey = key, Format = ApiFormat.OpenAIImages,
        Endpoint = $"https://{id}.example.com/private-path/v1"
    };

    private async Task<CapabilityDefinition> ToolAsync() =>
        Assert.Single(await _source.DiscoverAsync("agent", _agent.Config, _user, default));

    [Fact]
    public async Task DiscoveryRequiresValidTurnBindingsAndAuthorizedImageProfiles()
    {
        Assert.Empty(await _source.DiscoverAsync("wrong", _agent.Config, _user, default));
        Assert.Empty(await _source.DiscoverAsync("agent", new AgentConfig { TenantId = "tenant" }, _user, default));
        Assert.Empty(await _source.DiscoverAsync("agent", _agent.Config, new AgentUserContext
        {
            TenantId = "other", UserId = "user"
        }, default));
        _allowed.Clear();
        Assert.Empty(await _source.DiscoverAsync("agent", _agent.Config, _user, default));
        _allowed.UnionWith(["art/model-art", "other/model-other"]);
        _profiles[0].TenantId = "foreign";
        _profiles[1].Format = ApiFormat.OpenAIChatCompletions;
        Assert.Empty(await _source.DiscoverAsync("agent", _agent.Config, _user, default));
        _secrets.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SchemaAndApprovalExposeOnlyAuthorizedChoicesAndNoSecrets()
    {
        _allowed.Remove("other/model-other");
        CapabilityDefinition tool = await ToolAsync();
        Assert.DoesNotContain("other", tool.ParametersJsonSchema);
        Assert.DoesNotContain("secret", tool.ParametersJsonSchema);
        Assert.DoesNotContain("example.com", tool.ParametersJsonSchema);
        Assert.NotNull(tool.Approval);
        var args = new Dictionary<string, object?> { ["prompt"] = "bread" };
        string preview = tool.Approval.BuildPreview(args);
        Assert.DoesNotContain("secret", preview);
        Assert.DoesNotContain("private-path", preview);
        using JsonDocument json = JsonDocument.Parse(preview);
        Assert.Equal("https://art.example.com", json.RootElement.GetProperty("provider").GetString());
        Assert.Equal("model-art", json.RootElement.GetProperty("model").GetString());
        Assert.Equal("128x128", json.RootElement.GetProperty("size").GetString());
        args["profileId"] = "other";
        Assert.Throws<ArgumentException>(() => tool.Approval.BuildPreview(args));
        Assert.True((await tool.Invoke(args, default)).IsError);
        _secrets.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("permission")]
    [InlineData("binding")]
    [InlineData("size")]
    [InlineData("endpoint")]
    [InlineData("model")]
    [InlineData("deleted")]
    public async Task RechecksModelAndBindingAfterApprovalBeforeResolvingSecrets(string change)
    {
        CapabilityDefinition tool = await ToolAsync();
        var args = new Dictionary<string, object?> { ["prompt"] = "bread" };
        Assert.Contains("model-art", tool.Approval!.BuildPreview(args));
        switch (change)
        {
            case "permission": _allowed.Clear(); break;
            case "binding": _agent.Config.OpenCode.ImageModels = []; break;
            case "size": _agent.Config.OpenCode.ImageModels![0].Sizes[0] = "64x64"; break;
            case "endpoint": _profiles[1].Endpoint = "https://new.example.com/v1"; break;
            case "model": _profiles[1].ModelId = "replacement"; break;
            case "deleted": _profiles.RemoveAt(1); break;
        }
        ToolResult result = await tool.Invoke(args, default);
        Assert.True(result.IsError);
        Assert.Contains("image_model_unavailable", result.Content);
        _secrets.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task UnresolvableCredentialDoesNotSendAnAnonymousRequest()
    {
        var tool = await ToolAsync();
        _secrets.Setup(c => c.ResolveAsync("tenant", "protected-secret", default)).ReturnsAsync((string?)null);
        var result = await tool.Invoke(new Dictionary<string, object?> { ["prompt"] = "bread" }, default);
        Assert.True(result.IsError);
        Assert.Contains("image_model_unavailable", result.Content);
        _provider.Verify(p => p.GenerateAsync(It.IsAny<LlmProviderProfile>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("prompt", " ")]
    [InlineData("prompt", 42)]
    [InlineData("size", "128x128")]
    [InlineData("profileId", "unbound")]
    [InlineData("endpoint", "https://other.test")]
    public async Task RejectsOverridesAndUnsupportedPerModelSizes(string key, object value)
    {
        var args = new Dictionary<string, object?> { ["prompt"] = "bread", ["profileId"] = "other" };
        args[key] = value;
        Assert.True((await (await ToolAsync()).Invoke(args, default)).IsError);
        _secrets.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(SKEncodedImageFormat.Png, "image/png")]
    [InlineData(SKEncodedImageFormat.Jpeg, "image/jpeg")]
    [InlineData(SKEncodedImageFormat.Webp, "image/webp")]
    public async Task SelectedConnectionUsesResolvedKeyAndStoresReferencedImage(SKEncodedImageFormat format, string mime)
    {
        _provider.Setup(p => p.GenerateAsync(It.Is<LlmProviderProfile>(c =>
            c.Id == "other" && c.ApiKey == "resolved-secret"), "bread", "256x256", default))
            .ReturnsAsync(Encode(format, 256));
        var args = JsonSerializer.Deserialize<Dictionary<string, object?>>("""{"prompt":"bread","profileId":"other"}""")!;
        var tool = await ToolAsync();
        Assert.Contains("other.example.com", tool.Approval!.BuildPreview(args));
        ToolResult result = await tool.Invoke(args, default);
        Assert.False(result.IsError, result.Content);
        Assert.DoesNotContain("secret", result.Content);
        Assert.DoesNotContain("example.com", result.Content);
        using JsonDocument json = JsonDocument.Parse(result.Content);
        string id = json.RootElement.GetProperty("fileId").GetString()!;
        FileAsset? file = await _files.GetReferencedAsync(id, _context.Scope!, default);
        Assert.NotNull(file);
        Assert.Equal(mime, file.MediaType);
        Assert.Equal(FileAssetSource.Agent, file.Source);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CorruptOrWrongSizeResponseCreatesNoAsset(bool corrupt)
    {
        _provider.Setup(p => p.GenerateAsync(It.IsAny<LlmProviderProfile>(), "bread", "128x128", default))
            .ReturnsAsync(corrupt ? "not an image"u8.ToArray() : Encode(SKEncodedImageFormat.Png, 64));
        var args = new Dictionary<string, object?> { ["prompt"] = "bread" };
        Assert.True((await (await ToolAsync()).Invoke(args, default)).IsError);
        Assert.Empty(await _files.ListAsync(_context.Scope!, default));
    }

    private static byte[] Encode(SKEncodedImageFormat format, int size)
    {
        using SKBitmap bitmap = new(size, size);
        using SKData image = bitmap.Encode(format, 100);
        return image.ToArray();
    }
}
