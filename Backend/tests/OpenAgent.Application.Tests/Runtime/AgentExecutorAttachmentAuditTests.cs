using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenAgent.Application.Execution;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Contracts.Security;
using OpenAgent.Application.Tests.TestDoubles;
using AgentExecutorUsageTests = OpenAgent.Application.Tests.Runtime.AgentExecutorUsageTests;
using Xunit;

namespace OpenAgent.Application.Tests.Runtime;

/// <summary>
/// 执行器层的附件审计发布：带 FileIds 的请求经过**生产装配**的
/// RuntimeAgentExecutor（AddAgentApplication 注册，含新的 fileReader 注入）后，
/// 附件 JSON 必须落在当前 Activity 的 openagent.attachment.N 标签上——
/// 这是审计网关提取附件的唯一入口。同时验证附件读取失败绝不影响对话。
/// </summary>
public class AgentExecutorAttachmentAuditTests
{
    private static readonly AgentUserContext User = new()
    {
        TenantId = "tenant-1",
        UserId = "user-1",
        IsAuthenticated = true
    };

    private sealed class FakeFileService : IFileAssetService
    {
        public Dictionary<string, FileAsset> Assets { get; } = [];
        public Dictionary<string, byte[]> Data { get; } = [];
        public HashSet<string> FailRead { get; } = [];

        public Task<FileAsset?> GetAsync(string fileId, FileAssetScope scope, CancellationToken ct)
            => Task.FromResult(Assets.GetValueOrDefault(fileId));

        public Task<FileAsset?> GetReferencedAsync(string fileId, FileAssetScope scope, CancellationToken ct)
            => Task.FromResult(Assets.GetValueOrDefault(fileId));

        public Task<FileAssetContent> ReadAsync(string fileId, FileAssetScope scope, CancellationToken ct, long? maxBytes = null)
        {
            if (FailRead.Contains(fileId))
            {
                return Task.FromException<FileAssetContent>(new IOException("store down"));
            }
            return Task.FromResult(new FileAssetContent { Asset = Assets[fileId], Data = Data[fileId] });
        }

        public Task<IReadOnlyList<FileAsset>> ListAsync(FileAssetScope scope, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<FileAsset>> ListRecentOutputsAsync(FileAssetScope scope, int limit, CancellationToken ct) => throw new NotSupportedException();
        public Task EnsureReferencesAsync(IReadOnlyList<string> fileIds, FileAssetScope scope, CancellationToken ct) => Task.CompletedTask;
        public Task<FileAsset> UploadAsync(FileAssetCreateRequest request, Stream content, FileAssetScope scope, CancellationToken ct) => throw new NotSupportedException();
        public Task<FileDownload> PrepareDownloadAsync(string fileId, FileAssetScope scope, CancellationToken ct) => throw new NotSupportedException();
        public Task CopyObjectToAsync(string objectKey, FileAssetScope scope, Stream destination, CancellationToken ct, long? maxBytes = null) => throw new NotSupportedException();
        public Task CopyReferencedToAsync(string fileId, FileAssetScope scope, Stream destination, long maxBytes, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> ReadTextAsync(string fileId, FileAssetScope scope, CancellationToken ct) => throw new NotSupportedException();
        public Task<byte[]> ReadObjectAsync(string objectKey, FileAssetScope scope, CancellationToken ct, long? maxBytes = null) => throw new NotSupportedException();
        public Task<string> ReadObjectTextAsync(string objectKey, FileAssetScope scope, CancellationToken ct) => throw new NotSupportedException();
    }

    private static FileAsset Asset(string fileId, string name, string mime, long length) => new()
    {
        FileId = fileId,
        TenantId = "tenant-1",
        OwnerUserId = "user-1",
        FileName = name,
        MediaType = mime,
        Length = length,
        Sha256 = new string('a', 64),
        ObjectKey = $"tenants/tenant-1/files/{fileId}",
        Source = FileAssetSource.UserUpload,
        State = FileAssetState.Ready,
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static AgentRequest RequestWithFiles(params string[] fileIds) => new()
    {
        Query = "看看这个附件",
        AgentId = "test-agent",
        LlmProfileId = "test-model",
        ConversationId = "attachments-conversation",
        TraceId = "trace-attachments",
        FileIds = fileIds
    };

    private static ScriptedRuntimeDriver RespondDriver() => new(
    [
        new AgentStreamEvent { Type = AgentStreamEventType.Content, Content = "收到" },
        new AgentStreamEvent { Type = AgentStreamEventType.Usage, ModelId = "configured-model", Usage = new TokenUsage { PromptTokens = 1, CompletionTokens = 1, TotalTokens = 2 } }
    ]);

    /// <summary>监听 OpenAgent.Engine 源并保留轮次 Activity，供断言标签。</summary>
    private sealed class TurnActivityListener : IDisposable
    {
        private readonly ActivityListener _listener;
        public Activity? Turn { get; private set; }

        public TurnActivityListener(string traceId)
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "OpenAgent.Engine",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = activity =>
                {
                    if (Equals(activity.GetTagItem(AuditAttributeNames.TraceId), traceId) && Turn is null)
                    {
                        Turn = activity;
                    }
                }
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public void Dispose() => _listener.Dispose();
    }

    [Fact]
    public async Task ExecuteAsync_WithFileIds_PublishesAttachmentTagsOnTheTurnActivity()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47];
        FakeFileService files = new();
        files.Assets["file-1"] = Asset("file-1", "图表.png", "image/png", png.Length);
        files.Data["file-1"] = png;
        files.Assets["file-2"] = Asset("file-2", "说明.md", "text/markdown", 6);
        files.Data["file-2"] = "标题123"u8.ToArray();

        ScriptedRuntimeDriver driver = RespondDriver();
        await using AgentExecutorUsageTests.TestRuntime runtime = AgentExecutorUsageTests.CreateRuntime(driver, configure: services =>
        {
            services.RemoveAll<IFileAssetService>();
            services.AddSingleton<IFileAssetService>(files);
        });

        using TurnActivityListener listener = new("trace-attachments");
        using ActivitySource source = new("OpenAgent.Engine");
        using Activity? activity = source.StartActivity("POST /api/v1/agent/chat");
        Assert.NotNull(activity);

        AgentResponse response = await runtime.Executor.ExecuteAsync(
            RequestWithFiles("file-1", "file-2"), User, CancellationToken.None);

        // 轮次本身成功：附件发布不改变对话行为。
        Assert.True(response.Success);
        Assert.Equal("收到", response.Content);

        Activity? turn = listener.Turn ?? activity;
        using JsonDocument first = JsonDocument.Parse(Assert.IsType<string>(turn.GetTagItem("openagent.attachment.0")));
        Assert.Equal("file-1", first.RootElement.GetProperty("fileId").GetString());
        Assert.Equal("图表.png", first.RootElement.GetProperty("fileName").GetString());
        Assert.Equal("image/png", first.RootElement.GetProperty("mediaType").GetString());
        Assert.Equal(4, first.RootElement.GetProperty("bytes").GetInt64());
        Assert.Equal(Convert.ToBase64String(png), first.RootElement.GetProperty("dataB64").GetString());

        using JsonDocument second = JsonDocument.Parse(Assert.IsType<string>(turn.GetTagItem("openagent.attachment.1")));
        Assert.Equal("说明.md", second.RootElement.GetProperty("fileName").GetString());
        Assert.Null(turn.GetTagItem("openagent.attachment.2"));
    }

    [Fact]
    public async Task ExecuteAsync_WithoutFileIds_PublishesNoAttachmentTags()
    {
        ScriptedRuntimeDriver driver = RespondDriver();
        await using AgentExecutorUsageTests.TestRuntime runtime = AgentExecutorUsageTests.CreateRuntime(driver);

        using TurnActivityListener listener = new("trace-attachments");
        using ActivitySource source = new("OpenAgent.Engine");
        using Activity? activity = source.StartActivity("POST /api/v1/agent/chat");
        Assert.NotNull(activity);

        await runtime.Executor.ExecuteAsync(
            RequestWithFiles(), User, CancellationToken.None);

        Assert.Null((listener.Turn ?? activity).GetTagItem("openagent.attachment.0"));
    }

    [Fact]
    public async Task ExecuteAsync_FileReadFailure_StillSucceedsAndPublishesMetadataOnly()
    {
        FakeFileService files = new();
        files.Assets["broken"] = Asset("broken", "broken.pdf", "application/pdf", 100);
        files.Data["broken"] = new byte[100];
        files.FailRead.Add("broken");

        ScriptedRuntimeDriver driver = RespondDriver();
        await using AgentExecutorUsageTests.TestRuntime runtime = AgentExecutorUsageTests.CreateRuntime(driver, configure: services =>
        {
            services.RemoveAll<IFileAssetService>();
            services.AddSingleton<IFileAssetService>(files);
        });

        using TurnActivityListener listener = new("trace-attachments");
        using ActivitySource source = new("OpenAgent.Engine");
        using Activity? activity = source.StartActivity("POST /api/v1/agent/chat");
        Assert.NotNull(activity);

        AgentResponse response = await runtime.Executor.ExecuteAsync(
            RequestWithFiles("broken"), User, CancellationToken.None);

        Assert.True(response.Success, "附件读取失败不得影响轮次执行");
        using JsonDocument json = JsonDocument.Parse(
            Assert.IsType<string>((listener.Turn ?? activity).GetTagItem("openagent.attachment.0")));
        Assert.Equal(100, json.RootElement.GetProperty("bytes").GetInt64());
        Assert.False(json.RootElement.TryGetProperty("dataB64", out _));
    }
}
