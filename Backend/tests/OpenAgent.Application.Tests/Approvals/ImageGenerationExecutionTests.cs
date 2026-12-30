using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Moq;
using OpenAgent.Application.Tests.Runtime;
using OpenAgent.Capabilities.Files.Tools.Images;
using OpenAgent.Capabilities.Tests.TestDoubles;
using OpenAgent.Capabilities.Security;
using OpenAgent.Contracts.Approvals;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Models;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Contracts.Security;
using SkiaSharp;
using Xunit;

namespace OpenAgent.Application.Tests.Approvals;

public sealed class ImageGenerationExecutionTests
{
    [Theory]
    [InlineData(true, HttpStatusCode.OK, ToolApprovalExecutionState.Executed)]
    [InlineData(false, HttpStatusCode.OK, ToolApprovalExecutionState.NotExecuted)]
    [InlineData(true, HttpStatusCode.BadGateway, ToolApprovalExecutionState.Failed)]
    public async Task RuntimeRequiresApprovalAndPublishesOnlySuccessfulGenerations(
        bool approve, HttpStatusCode status, ToolApprovalExecutionState expected)
    {
        using Gateway gateway = new(status);
        var driver = new Driver();
        var files = new RecordingFileAssetRepository();
        Mock<IConversationTurnWriter> writer = new();
        writer.Setup(w => w.Dispatch("generate_image")).Returns("generation");
        Mock<IConversationTurnJournal> journal = new();
        journal.Setup(j => j.Begin(It.IsAny<TurnContext>(), It.IsAny<Guid>(), It.IsAny<string>())).Returns(writer.Object);
        await using var runtime = AgentExecutorUsageTests.CreateRuntime(driver, configure: services =>
        {
            Configure(services, gateway, files);
            services.AddSingleton(journal.Object);
        });
        using var scope = runtime.CreateScope();
        var approvals = scope.ServiceProvider.GetRequiredService<IToolApprovalService>();
        AgentUserContext user = new() { UserId = "user-1", TenantId = "tenant-1" };
        AgentRequest request = new() { AgentId = "agent", ConversationId = "chat", Query = "draw a tree" };
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
        await foreach (var item in runtime.Executor.ExecuteStreamingAsync(request, user, timeout.Token))
        {
            if (item.Type != AgentStreamEventType.ApprovalRequested) continue;
            Assert.Equal(0, gateway.Calls);
            Assert.Contains("images.example.com", item.Content);
            Assert.DoesNotContain("secret", item.Content);
            await approvals.DecideAsync("tenant-1", item.ApprovalId!, approve, "user-1", timeout.Token);
        }
        var record = Assert.Single(await approvals.ListAsync("tenant-1", "chat"));
        Assert.Equal(expected, record.Execution);
        Assert.Equal(approve ? 1 : 0, gateway.Calls);
        writer.Verify(w => w.Acknowledge("generation", It.IsAny<string>(), expected == ToolApprovalExecutionState.Failed),
            approve ? Times.Once() : Times.Never());
        if (expected == ToolApprovalExecutionState.Executed)
        {
            var asset = Assert.Single(files.Assets.Values);
            Assert.Contains(asset.FileId, driver.Published);
            Assert.Contains($"chat:{asset.FileId}", files.References);
        }
        else
        {
            Assert.Null(driver.Published);
            Assert.Empty(files.Assets);
        }
    }

    [Fact]
    public async Task PermissionRevokedWhileAwaitingApprovalDoesNotCallGateway()
    {
        using Gateway gateway = new(HttpStatusCode.OK);
        var driver = new Driver();
        bool revoked = false;
        await using var runtime = AgentExecutorUsageTests.CreateRuntime(driver, configure: services =>
        {
            Configure(services, gateway, new RecordingFileAssetRepository());
            services.AddScoped<IAgentAuthorizationService>(_ =>
            {
                // The production authorization service caches Agent policy for one scope.
                bool granted = !revoked;
                var authorization = new Mock<IAgentAuthorizationService>();
                authorization.Setup(a => a.IsAuthorizedAsync(It.IsAny<AgentAuthorizationRequest>(),
                    It.IsAny<IAgentUserContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(granted);
                return authorization.Object;
            });
        });
        using var scope = runtime.CreateScope();
        var approvals = scope.ServiceProvider.GetRequiredService<IToolApprovalService>();
        AgentUserContext user = new() { UserId = "user-1", TenantId = "tenant-1" };
        AgentRequest request = new() { AgentId = "agent", ConversationId = "chat", Query = "draw a tree" };
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
        await foreach (var item in runtime.Executor.ExecuteStreamingAsync(request, user, timeout.Token))
        {
            if (item.Type != AgentStreamEventType.ApprovalRequested) continue;
            revoked = true;
            await approvals.DecideAsync("tenant-1", item.ApprovalId!, true, "user-1", timeout.Token);
        }
        Assert.True(revoked);
        Assert.Equal(0, gateway.Calls);
        Assert.Contains("authorization_changed", driver.Result);
        Assert.Equal(ToolApprovalExecutionState.Failed, Assert.Single(await approvals.ListAsync("tenant-1", "chat")).Execution);
    }

    [Fact]
    public async Task MissingApprovalServiceDoesNotPermitGeneration()
    {
        using Gateway gateway = new(HttpStatusCode.OK);
        var driver = new Driver();
        await using var runtime = AgentExecutorUsageTests.CreateRuntime(driver, configure: services =>
        {
            Configure(services, gateway, new RecordingFileAssetRepository());
            services.RemoveAll<IToolApprovalService>();
        });
        AgentUserContext user = new() { UserId = "user-1", TenantId = "tenant-1" };
        AgentRequest request = new() { AgentId = "agent", ConversationId = "chat", Query = "draw a tree" };
        await foreach (var item in runtime.Executor.ExecuteStreamingAsync(request, user, default))
            Assert.NotEqual(AgentStreamEventType.ApprovalRequested, item.Type);
        Assert.Contains("approval_unavailable", driver.Result);
        Assert.Equal(0, gateway.Calls);
    }

    private static void Configure(IServiceCollection services, Gateway gateway, RecordingFileAssetRepository files)
    {
        AgentConfig config = new()
        {
            TenantId = "tenant-1",
            OpenCode = new() { ImageModels = [new() { ProfileId = "art", Sizes = ["128x128"] }] }
        };
        LlmProviderProfile profile = new()
        {
            Id = "art", ModelId = "vendor-model", Format = ApiFormat.OpenAIImages,
            TenantId = "tenant-1", Endpoint = "https://images.example.com/api/v1", ApiKey = "protected-current"
        };
        Mock<IAgentRuntimeResolver> runtime = new();
        runtime.Setup(r => r.ResolveAsync("agent", It.IsAny<string>(), It.IsAny<IAgentUserContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentRuntimeProfile { AgentId = "agent", Config = config, Model = new() });
        Mock<IAgentConfigRepository> agents = new();
        agents.Setup(a => a.GetAsync("tenant-1", "agent", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentConfigEntity { AgentId = "agent", TenantId = "tenant-1", Config = config });
        Mock<ILlmConfigRepository> catalog = new();
        catalog.Setup(c => c.ListAsync("tenant-1", It.IsAny<CancellationToken>())).ReturnsAsync([profile]);
        catalog.Setup(c => c.GetAsync("tenant-1", "art", It.IsAny<CancellationToken>())).ReturnsAsync(profile);
        Mock<ILlmConfigProvider> models = new();
        // Chat configuration may still have a cached credential from before key rotation.
        models.Setup(m => m.GetAsync("tenant-1", "art", It.IsAny<CancellationToken>())).ReturnsAsync(new LlmProviderProfile
        {
            Id = profile.Id, ModelId = profile.ModelId, Format = profile.Format, TenantId = profile.TenantId,
            Endpoint = profile.Endpoint, ApiKey = "stale"
        });
        Mock<IAgentSecretResolver> secrets = new();
        secrets.Setup(s => s.ResolveAsync("tenant-1", "protected-current", It.IsAny<CancellationToken>())).ReturnsAsync("secret");
        services.AddSingleton(secrets.Object);
        services.AddSingleton(runtime.Object);
        services.AddSingleton(agents.Object);
        services.AddSingleton(catalog.Object);
        services.AddSingleton(models.Object);
        services.AddSingleton<IFileAssetRepository>(files);
        services.AddSingleton<IFileObjectStore, RecordingFileObjectStore>();
        services.AddSingleton(Options.Create(new FileAssetOptions { Enabled = true }));
        services.AddHttpClient(nameof(OpenAICompatibleImageProvider)).ConfigurePrimaryHttpMessageHandler(() => gateway);
    }

    private sealed class Driver : IAgentRuntimeDriver
    {
        internal string? Result { get; private set; }
        internal string? Published { get; private set; }

        public async IAsyncEnumerable<AgentStreamEvent> RunAsync(RuntimeInvocation invocation,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            RuntimeTool generate = invocation.Tools.Single(t => t.Name == "generate_image");
            Result = await generate.InvokeAsync(new Dictionary<string, object?> { ["prompt"] = "tree" }, cancellationToken);
            using var json = JsonDocument.Parse(Result);
            if (json.RootElement.TryGetProperty("fileId", out var id))
            {
                RuntimeTool publish = invocation.Tools.Single(t => t.Name == "publish_files");
                Published = await publish.InvokeAsync(new Dictionary<string, object?> { ["fileIds"] = new[] { id.GetString() } }, cancellationToken);
            }
            yield return new AgentStreamEvent { Type = AgentStreamEventType.Content, Content = "done" };
        }
    }

    private sealed class Gateway(HttpStatusCode status) : HttpMessageHandler
    {
        internal int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal("https://images.example.com/api/v1/images/generations", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer secret", request.Headers.Authorization!.ToString());
            using SKBitmap bitmap = new(128, 128);
            using SKData image = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = JsonContent.Create(new { data = new[] { new { b64_json = image.ToArray() } } })
            });
        }
    }
}
