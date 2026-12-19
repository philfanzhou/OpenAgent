using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using OpenAgent.Capabilities.Files.Requests;
using OpenAgent.Capabilities.Files.Services;
using OpenAgent.Capabilities.Files.Tools.Images;
using OpenAgent.Capabilities.Tests.TestDoubles;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Contracts.Files;
using SkiaSharp;
using Xunit;

namespace OpenAgent.Capabilities.Tests.Images;

public sealed class ImageGenerationTests
{
    [Theory]
    [InlineData(false, "tenant", "agent")]
    [InlineData(true, "other", "agent")]
    [InlineData(true, "tenant", "other")]
    public async Task DiscoveryRequiresExplicitAccess(bool enabled, string tenant, string agent)
    {
        using HttpClient client = new(new Handler());
        var (source, _, _) = Create(client, enabled, tenant);
        Assert.Empty(await source.DiscoverAsync(agent, null!, null!, default));
    }

    [Fact]
    public async Task ApprovedToolStoresReferencedPngAndReturnsMetadata()
    {
        using HttpClient client = new(new Handler());
        var (source, files, scope) = Create(client);
        CapabilityDefinition tool = Assert.Single(await source.DiscoverAsync("agent", null!, null!, default));
        Assert.NotNull(tool.Approval);
        ToolResult result = await tool.Invoke(new Dictionary<string, object?> { ["prompt"] = "bread" }, default);
        Assert.False(result.IsError, result.Content);
        Assert.DoesNotContain("b64_json", result.Content);
        using JsonDocument json = JsonDocument.Parse(result.Content);
        string id = json.RootElement.GetProperty("fileId").GetString()!;
        FileAsset? file = await files.GetReferencedAsync(id, scope, default);
        Assert.NotNull(file);
        Assert.Equal("image/png", file.MediaType);
        Assert.Equal(FileAssetSource.Agent, file.Source);
    }

    [Fact]
    public async Task InvalidInputAndMalformedResponseProduceNoFiles()
    {
        Handler handler = new() { Malformed = true };
        using HttpClient client = new(handler);
        var (source, files, scope) = Create(client);
        CapabilityDefinition tool = Assert.Single(await source.DiscoverAsync("agent", null!, null!, default));
        Assert.True((await tool.Invoke(new Dictionary<string, object?> { ["prompt"] = " " }, default)).IsError);
        Assert.Equal(0, handler.Calls);
        ToolResult result = await tool.Invoke(new Dictionary<string, object?> { ["prompt"] = "bread" }, default);
        Assert.True(result.IsError);
        Assert.DoesNotContain("secret", result.Content);
        Assert.Equal(1, handler.Calls);
        Assert.Empty(await files.ListAsync(scope, default));
    }

    private static (ImageGenerationCapabilitySource, IFileAssetService, FileAssetScope) Create(
        HttpClient client, bool enabled = true, string tenant = "tenant")
    {
        var options = Options.Create(new ImageGenerationOptions
        {
            Enabled = enabled, AgentId = "agent", TenantId = "tenant", Model = "test", ApiKey = "secret"
        });
        var assets = Options.Create(new FileAssetOptions { Enabled = true });
        var context = new FileAssetExecutionContext();
        context.Set(new() { TenantId = tenant, UserId = "user", ConversationId = "chat", TraceId = "trace", AgentId = "agent" });
        var files = new FileAssetService(new RecordingFileAssetRepository(), new RecordingFileObjectStore(), assets);
        return (new(options, assets, context, new(client, options), files), files, context.Scope!);
    }

    private sealed class Handler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public bool Malformed { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal("Bearer secret", request.Headers.Authorization?.ToString());
            Assert.Equal("https://api.openai.com/v1/images/generations", request.RequestUri?.AbsoluteUri);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal("bread", body.GetProperty("prompt").GetString());
            Assert.Equal("test", body.GetProperty("model").GetString());
            using SKBitmap bitmap = new(1024, 1024);
            using SKData png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            string encoded = Malformed ? "secret!" : Convert.ToBase64String(png.ToArray());
            return new() { Content = JsonContent.Create(new { data = new[] { new { b64_json = encoded } } }) };
        }
    }
}
