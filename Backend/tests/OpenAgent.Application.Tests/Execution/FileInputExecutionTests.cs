using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using OpenAgent.Application.Tests.Runtime;
using OpenAgent.Application.Tests.TestDoubles;
using OpenAgent.Capabilities.Files.Services;
using OpenAgent.Capabilities.Tests.TestDoubles;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Security;
using Xunit;

namespace OpenAgent.Application.Tests.Execution;

public sealed class FileInputExecutionTests
{
    [Theory]
    [InlineData("input.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")]
    [InlineData("original.png", "image/png")]
    public async Task ExecuteAsync_TextOnlyModelReceivesOriginalAttachmentsThroughWorkspace(string name, string mediaType)
    {
        RecordingFileAssetRepository repository = new();
        RecordingFileObjectStore objects = new();
        IOptions<FileAssetOptions> assets = Options.Create(new FileAssetOptions { Enabled = true });
        FileAssetService files = new(repository, objects, assets);
        byte[] original = [0, 255, 128, 10, 13];
        await using MemoryStream stream = new(original);
        FileAsset asset = await files.UploadAsync(new() { FileName = name, MediaType = mediaType, Source = FileAssetSource.UserUpload },
            stream, new() { TenantId = "tenant-1", UserId = "user-1" }, default);
        FileInputRuntimeDriver driver = new();
        await using AgentExecutorUsageTests.TestRuntime runtime = AgentExecutorUsageTests.CreateRuntime(driver, configure: services =>
        {
            services.RemoveAll<IFileAssetRepository>();
            services.AddSingleton<IFileAssetRepository>(repository);
            services.AddSingleton<IFileObjectStore>(objects);
            services.AddSingleton(assets);
            services.AddSingleton<IOptions<FileExchangeOptions>>(Options.Create(new FileExchangeOptions { Enabled = true }));
        });
        await runtime.Executor.ExecuteAsync(new AgentRequest
        {
            AgentId = "test-agent", LlmProfileId = "test-model", ConversationId = "files", Query = "Process this file.", FileIds = [asset.FileId]
        }, new AgentUserContext { TenantId = "tenant-1", UserId = "user-1" }, default);
        Assert.Equal(original, driver.Inputs[asset.FileId]);
        Assert.Equal(asset.Sha256, Assert.Single(driver.Preparation!.Files).File.Sha256);
        Assert.Contains("files:" + asset.FileId, repository.References);
    }

    [Fact]
    public async Task ExecuteAsync_AttachmentsArePublishedToTheAuditSpan()
    {
        // Regression (production): the audit publish ran BEFORE the workspace import bound the file
        // to the conversation, so GetReferencedAsync returned null for every attachment and the
        // audit console showed the turn without its files — while the model read them fine.
        ConcurrentQueue<Activity> stopped = new();
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == "OpenAgent.Engine",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = stopped.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);

        RecordingFileAssetRepository repository = new();
        RecordingFileObjectStore objects = new();
        IOptions<FileAssetOptions> assets = Options.Create(new FileAssetOptions { Enabled = true });
        FileAssetService files = new(repository, objects, assets);
        byte[] content = "audit me"u8.ToArray();
        await using MemoryStream stream = new(content);
        FileAsset asset = await files.UploadAsync(new() { FileName = "notes.txt", MediaType = "text/plain", Source = FileAssetSource.UserUpload },
            stream, new() { TenantId = "tenant-1", UserId = "user-1" }, default);
        FileInputRuntimeDriver driver = new();
        await using AgentExecutorUsageTests.TestRuntime runtime = AgentExecutorUsageTests.CreateRuntime(driver, configure: services =>
        {
            services.RemoveAll<IFileAssetRepository>();
            services.AddSingleton<IFileAssetRepository>(repository);
            services.AddSingleton<IFileObjectStore>(objects);
            services.AddSingleton(assets);
            services.AddSingleton<IOptions<FileExchangeOptions>>(Options.Create(new FileExchangeOptions { Enabled = true }));
            services.AddSingleton<IFileAssetService>(files);
        });

        await runtime.Executor.ExecuteAsync(new AgentRequest
        {
            AgentId = "test-agent", LlmProfileId = "test-model", ConversationId = "audit-files", Query = "Process this file.", FileIds = [asset.FileId]
        }, new AgentUserContext { TenantId = "tenant-1", UserId = "user-1" }, default);

        // Other tests run in parallel in the same process and also stop ConversationTurn spans;
        // pick the one that actually carries our attachment.
        Activity? turn = stopped.FirstOrDefault(a =>
            a.GetTagItem("openagent.attachment.0") is string json &&
            json.Contains($"\"fileId\":\"{asset.FileId}\"", StringComparison.Ordinal));
        Assert.NotNull(turn);
        string published = (string)turn.GetTagItem("openagent.attachment.0")!;
        Assert.Contains("\"fileName\":\"notes.txt\"", published);
        Assert.Contains("\"mediaType\":\"text/plain\"", published);
        Assert.Contains("\"dataB64\":", published); // content went with it, not metadata only
    }
}
