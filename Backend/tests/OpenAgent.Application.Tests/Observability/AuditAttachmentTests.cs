using System.Diagnostics;
using System.Text.Json;
using OpenAgent.Application.Observability;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;
using Xunit;

namespace OpenAgent.Application.Tests.Observability;

/// <summary>
/// 附件进审计面的契约：
/// 1. <c>openagent.attachment.N</c> 标签的 JSON 必须是网关解析的 camelCase 字段；
/// 2. 构建器对超限/读取失败/截断一律退化为"仅元数据"，绝不让审计发布拖垮对话；
/// 3. bytes 与 dataB64 解码长度必须一致——网关对不符的附件整批拒绝（fail-closed）。
/// </summary>
public class AuditAttachmentTests
{
    private static readonly FileAssetScope Scope = new()
    {
        TenantId = "tenant-1",
        UserId = "user-1",
        ConversationId = "conv-1"
    };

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

    private sealed class FakeFileService : IFileAssetService
    {
        public Dictionary<string, FileAsset> Assets { get; } = [];
        public Dictionary<string, byte[]> Data { get; } = [];
        public HashSet<string> FailRead { get; } = [];
        public HashSet<string> TruncateRead { get; } = [];
        public bool FailLookup { get; set; }

        public Task<FileAsset?> GetAsync(string fileId, FileAssetScope scope, CancellationToken ct) => Task.FromResult(Assets.GetValueOrDefault(fileId));

        public Task<FileAsset?> GetReferencedAsync(string fileId, FileAssetScope scope, CancellationToken ct)
            => FailLookup
                ? Task.FromException<FileAsset?>(new InvalidOperationException("file service disabled"))
                : Task.FromResult(Assets.GetValueOrDefault(fileId));

        public Task<FileAssetContent> ReadAsync(string fileId, FileAssetScope scope, CancellationToken ct, long? maxBytes = null)
        {
            if (FailRead.Contains(fileId))
            {
                return Task.FromException<FileAssetContent>(new IOException("store down"));
            }
            byte[] data = Data[fileId];
            if (TruncateRead.Contains(fileId) && data.Length > 1)
            {
                data = data[..(data.Length / 2)];
            }
            return Task.FromResult(new FileAssetContent { Asset = Assets[fileId], Data = data });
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

    [Fact]
    public async Task BuildAsync_PublishesDataAndMatchesGatewayJsonShape()
    {
        byte[] png = [1, 2, 3, 4];
        FakeFileService files = new();
        files.Assets["f-1"] = Asset("f-1", "chart.png", "image/png", png.Length);
        files.Data["f-1"] = png;

        IReadOnlyList<AuditAttachment> result = await AuditAttachmentBuilder.BuildAsync(
            files, ["f-1"], Scope, CancellationToken.None);

        var attachment = Assert.Single(result);
        Assert.Equal("f-1", attachment.FileId);
        Assert.Equal("chart.png", attachment.FileName);
        Assert.Equal("image/png", attachment.MediaType);
        Assert.Equal(png.Length, attachment.Bytes);
        Assert.Equal(Convert.ToBase64String(png), attachment.DataB64);

        // 与网关（Python）解析的字段名逐一对应：camelCase。
        using JsonDocument doc = JsonDocument.Parse(attachment.ToJson());
        var root = doc.RootElement;
        Assert.Equal("f-1", root.GetProperty("fileId").GetString());
        Assert.Equal("chart.png", root.GetProperty("fileName").GetString());
        Assert.Equal("image/png", root.GetProperty("mediaType").GetString());
        Assert.Equal(png.Length, root.GetProperty("bytes").GetInt64());
        Assert.Equal(Convert.ToBase64String(png), root.GetProperty("dataB64").GetString());
    }

    [Fact]
    public async Task BuildAsync_OversizeFileBecomesMetadataOnly()
    {
        FakeFileService files = new();
        files.Assets["big"] = Asset("big", "big.iso", "application/octet-stream", 900_000_000);
        files.Data["big"] = new byte[16];

        var attachment = Assert.Single(await AuditAttachmentBuilder.BuildAsync(
            files, ["big"], Scope, CancellationToken.None));

        Assert.Null(attachment.DataB64);
        Assert.Equal(900_000_000, attachment.Bytes);
    }

    [Fact]
    public async Task BuildAsync_ReadFailureBecomesMetadataOnly()
    {
        FakeFileService files = new();
        files.Assets["f"] = Asset("f", "a.txt", "text/plain", 4);
        files.Data["f"] = new byte[4];
        files.FailRead.Add("f");

        var attachment = Assert.Single(await AuditAttachmentBuilder.BuildAsync(
            files, ["f"], Scope, CancellationToken.None));

        Assert.Null(attachment.DataB64);
        Assert.Equal(4, attachment.Bytes);
    }

    [Fact]
    public async Task BuildAsync_TruncatedReadBecomesMetadataOnly()
    {
        // 对象存储截断而不是报错时，bytes 与内容不一致；网关会拒绝
        // bytes 不符的附件并丢弃整批，这里必须先挡住。
        FakeFileService files = new();
        files.Assets["f"] = Asset("f", "a.txt", "text/plain", 8);
        files.Data["f"] = new byte[8];
        files.TruncateRead.Add("f");

        var attachment = Assert.Single(await AuditAttachmentBuilder.BuildAsync(
            files, ["f"], Scope, CancellationToken.None));

        Assert.Null(attachment.DataB64);
    }

    [Fact]
    public async Task BuildAsync_RespectsCountAndTotalBudget()
    {
        byte[] fourMb = new byte[4 * 1024 * 1024];
        FakeFileService files = new();
        for (int i = 0; i < 10; i++)
        {
            files.Assets[$"f{i}"] = Asset($"f{i}", $"f{i}.bin", "application/octet-stream", fourMb.Length);
            files.Data[$"f{i}"] = fourMb;
        }

        IReadOnlyList<AuditAttachment> result = await AuditAttachmentBuilder.BuildAsync(
            files, [.. files.Assets.Keys], Scope, CancellationToken.None);

        Assert.Equal(AuditAttachment.MaxPublishedCount, result.Count);
        // 总预算 10MB：前两个 4MB 文件带内容，其余仅元数据。
        Assert.Equal(2, result.Count(a => a.DataB64 is not null));
    }

    [Fact]
    public async Task BuildAsync_SkipsUnknownFilesAndDuplicates()
    {
        FakeFileService files = new();
        files.Assets["known"] = Asset("known", "k.txt", "text/plain", 2);
        files.Data["known"] = new byte[2];

        IReadOnlyList<AuditAttachment> result = await AuditAttachmentBuilder.BuildAsync(
            files, ["known", "missing", "known"], Scope, CancellationToken.None);

        var attachment = Assert.Single(result);
        Assert.Equal("known", attachment.FileId);
    }

    [Fact]
    public async Task BuildAsync_LookupFailureOrNoService_DegradesQuietly()
    {
        FakeFileService broken = new() { FailLookup = true };
        Assert.Empty(await AuditAttachmentBuilder.BuildAsync(broken, ["f"], Scope, CancellationToken.None));
        Assert.Empty(await AuditAttachmentBuilder.BuildAsync(null, ["f"], Scope, CancellationToken.None));
        Assert.Empty(await AuditAttachmentBuilder.BuildAsync(null, [], Scope, CancellationToken.None));
    }

    [Fact]
    public void PublishAttachments_WritesOrderedTagsOnTheCurrentActivity()
    {
        List<Activity> stopped = [];
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == "OpenAgent.Engine",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = stopped.Add,
        };
        ActivitySource.AddActivityListener(listener);

        using ActivitySource source = new("OpenAgent.Engine");
        using Activity? activity = source.StartActivity("POST /api/v1/agent/chat/stream");
        Assert.NotNull(activity);

        AuditActivityEnrichment.PublishAttachments(
        [
            new AuditAttachment { FileId = "a", FileName = "a.png", MediaType = "image/png", Bytes = 3, DataB64 = "QUJD" },
            new AuditAttachment { FileId = "b", FileName = "b.md", MediaType = "text/markdown", Bytes = 5, DataB64 = null },
        ]);

        Assert.Equal("""{"fileId":"a","fileName":"a.png","mediaType":"image/png","bytes":3,"dataB64":"QUJD"}""",
            activity.GetTagItem("openagent.attachment.0") as string);
        Assert.Equal("""{"fileId":"b","fileName":"b.md","mediaType":"text/markdown","bytes":5}""",
            activity.GetTagItem("openagent.attachment.1") as string);
        Assert.Null(activity.GetTagItem("openagent.attachment.2"));
    }

    [Fact]
    public void PublishAttachments_WithoutActivityOrAttachments_IsSilent()
    {
        // 无 Activity 时静默返回（与 PublishContent 同语义），不拖垮聊天。
        AuditActivityEnrichment.PublishAttachments([]);
        AuditActivityEnrichment.PublishAttachments(
        [
            new AuditAttachment { FileId = "a", FileName = "a", MediaType = "text/plain", Bytes = 1 }
        ]);
    }
}
