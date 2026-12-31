using OpenAgent.Capabilities.Tests.TestDoubles;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Files;
using OpenAgent.Application.Conversation.History;
using OpenAgent.Application.Conversation.Store;
using OpenAgent.Application.Conversation;
using OpenAgent.Application.Conversation.Lock;
using Moq;
using OpenAgent.Capabilities.Files.Multimodal;
using OpenAgent.Capabilities.Files.Requests;
using OpenAgent.Capabilities.Files.Services;
using OpenAgent.Application.Tests.TestDoubles;
using Xunit;

namespace OpenAgent.Application.Tests.Conversation;

public sealed class PlatformChatHistoryTests
{
    [Fact]
    public async Task BuildHistoryAsync_AttachesFilesToAssistantMessages()
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore();
        FileAsset asset = new()
        {
            FileId = "assistant-file",
            TenantId = "tenant-a",
            OwnerUserId = "user-a",
            FileName = "report.md",
            MediaType = "text/markdown",
            Length = 8,
            Sha256 = "sha",
            ObjectKey = $"files/tenants/{FileObjectTenantScope.CreatePartition("tenant-a")}/users/user-a/assistant-file",
            Source = FileAssetSource.Agent,
            State = FileAssetState.Ready,
            CreatedAt = DateTimeOffset.UtcNow
        };
        repository.Assets[asset.FileId] = asset;
        repository.References.Add("conversation-a:assistant-file");
        var service = new FileAssetService(
            repository,
            objects,
            Options.Create(new FileAssetOptions
            {
                Enabled = true,
                MaxFileSizeBytes = 1024,
                MaxFunctionReadBytes = 128
            }));
        var history = new PlatformChatHistory(
            new PlatformChatHistoryContext(
                new ConversationContext(
                    "conversation-a",
                    "tenant-a",
                    "user-a",
                    "agent-a",
                    null,
                    ConversationType.User),
                "model-a",
                "continue",
                [],
                SupportsMultimodal: false),
            new FileAssetExecutionContext(),
            conversationLock: null!,
            store: null!,
            NullLogger<PlatformChatHistory>.Instance,
            service,
            new NoopImageOptimizer(),
            Options.Create(new FileAssetOptions()));
        ConversationMessage stored = ConversationSessionStore.Message(
            1,
            "assistant",
            "Here is the report.",
            fileIds: [asset.FileId]);

        IReadOnlyList<ChatMessage> restored = await history.BuildHistoryAsync(
            [stored],
            CancellationToken.None);

        ChatMessage message = Assert.Single(restored);
        Assert.Contains(
            message.Contents.OfType<TextContent>(),
            content => content.Text.Contains("fileId=assistant-file", StringComparison.Ordinal));
        Assert.DoesNotContain(
            message.Contents.OfType<TextContent>(),
            content => content.Text.Contains("# Report", StringComparison.Ordinal));
        Assert.Equal(0, objects.ReadCount);
    }

    [Fact]
    public async Task BuildHistoryAsync_MultimodalModel_InlinesReferencedImage()
    {
        RecordingFileAssetRepository repository = new();
        RecordingFileObjectStore objects = new();
        FileAsset asset = new()
        {
            FileId = "assistant-image",
            TenantId = "tenant-a",
            OwnerUserId = "user-a",
            FileName = "chart.png",
            MediaType = "image/png",
            Length = 2,
            Sha256 = "sha",
            ObjectKey = $"files/tenants/{FileObjectTenantScope.CreatePartition("tenant-a")}/users/user-a/assistant-image",
            Source = FileAssetSource.Agent,
            State = FileAssetState.Ready,
            CreatedAt = DateTimeOffset.UtcNow
        };
        repository.Assets[asset.FileId] = asset;
        repository.References.Add("conversation-a:assistant-image");
        objects.ContentsByKey[asset.ObjectKey] = [0x89, 0x50];
        FileAssetService service = new(
            repository,
            objects,
            Options.Create(new FileAssetOptions
            {
                Enabled = true,
                MaxFileSizeBytes = 1024,
                MaxFunctionReadBytes = 128,
                MaxInlineImageBytes = 16,
                MaxInlineImageCount = 1
            }));
        PlatformChatHistory history = new(
            new PlatformChatHistoryContext(
                new ConversationContext("conversation-a", "tenant-a", "user-a", "agent-a", null, ConversationType.User),
                "model-a",
                "continue",
                [asset],
                SupportsMultimodal: true),
            new FileAssetExecutionContext(),
            conversationLock: null!,
            store: null!,
            NullLogger<PlatformChatHistory>.Instance,
            service,
            new NoopImageOptimizer(),
            Options.Create(new FileAssetOptions
            {
                MaxInlineImageBytes = 16,
                MaxInlineImageCount = 1
            }));

        ConversationMessage stored = ConversationSessionStore.Message(
            1,
            "assistant",
            "Here is the image.",
            fileIds: [asset.FileId]);

        IReadOnlyList<ChatMessage> restored = await history.BuildHistoryAsync(
            [stored],
            CancellationToken.None);

        ChatMessage message = Assert.Single(restored);
        DataContent image = Assert.Single(message.Contents.OfType<DataContent>());
        Assert.Equal("image/png", image.MediaType);
        Assert.Equal(1, objects.ReadCount);

        ChatMessage current = await history.CreateUserMessageAsync(CancellationToken.None);
        DataContent currentImage = Assert.Single(current.Contents.OfType<DataContent>());
        Assert.Equal("image/png", currentImage.MediaType);
        Assert.Equal(2, objects.ReadCount);
    }

    [Fact]
    public async Task BuildHistoryAsync_OlderTurnImages_DowngradedToDescriptor()
    {
        // 历史图片只在最近 N 个用户轮次内重放内联；窗口外的旧图片保留描述符，
        // 避免每次请求重复携带全部历史图片 token。
        RecordingFileAssetRepository repository = new();
        RecordingFileObjectStore objects = new();
        FileAsset asset = new()
        {
            FileId = "old-image",
            TenantId = "tenant-a",
            OwnerUserId = "user-a",
            FileName = "old.png",
            MediaType = "image/png",
            Length = 2,
            Sha256 = "sha",
            ObjectKey = $"files/tenants/{FileObjectTenantScope.CreatePartition("tenant-a")}/users/user-a/old-image",
            Source = FileAssetSource.UserUpload,
            State = FileAssetState.Ready,
            CreatedAt = DateTimeOffset.UtcNow
        };
        FileAsset recentAsset = new()
        {
            FileId = "recent-image",
            TenantId = "tenant-a",
            OwnerUserId = "user-a",
            FileName = "recent.png",
            MediaType = "image/png",
            Length = 2,
            Sha256 = "sha",
            ObjectKey = $"files/tenants/{FileObjectTenantScope.CreatePartition("tenant-a")}/users/user-a/recent-image",
            Source = FileAssetSource.UserUpload,
            State = FileAssetState.Ready,
            CreatedAt = DateTimeOffset.UtcNow
        };
        repository.Assets[asset.FileId] = asset;
        repository.Assets[recentAsset.FileId] = recentAsset;
        repository.References.Add("conversation-a:old-image");
        repository.References.Add("conversation-a:recent-image");
        objects.ContentsByKey[asset.ObjectKey] = [0x89, 0x50];
        objects.ContentsByKey[recentAsset.ObjectKey] = [0x89, 0x50];
        FileAssetService service = new(
            repository,
            objects,
            Options.Create(new FileAssetOptions
            {
                Enabled = true,
                MaxFileSizeBytes = 1024,
                MaxFunctionReadBytes = 128,
                MaxInlineImageBytes = 16,
                MaxInlineImageCount = 1
            }));
        PlatformChatHistory history = new(
            new PlatformChatHistoryContext(
                new ConversationContext("conversation-a", "tenant-a", "user-a", "agent-a", null, ConversationType.User),
                "model-a",
                "continue",
                [],
                SupportsMultimodal: true),
            new FileAssetExecutionContext(),
            conversationLock: null!,
            store: null!,
            NullLogger<PlatformChatHistory>.Instance,
            service,
            new NoopImageOptimizer(),
            Options.Create(new FileAssetOptions
            {
                MaxInlineImageBytes = 16,
                MaxInlineImageCount = 1,
                InlineImageHistoryTurns = 1
            }));

        List<ConversationMessage> stored =
        [
            // 第一轮（窗口外）：user 带旧图 + assistant 回复。
            ConversationSessionStore.Message(1, "user", "看旧图", fileIds: [asset.FileId]),
            ConversationSessionStore.Message(2, "assistant", "旧图说明"),
            // 第二轮（窗口内）：user 带新图 + assistant 回复。
            ConversationSessionStore.Message(3, "user", "看新图", fileIds: [recentAsset.FileId]),
            ConversationSessionStore.Message(4, "assistant", "新图说明")
        ];

        IReadOnlyList<ChatMessage> restored = await history.BuildHistoryAsync(
            stored,
            CancellationToken.None);

        ChatMessage recentUser = restored.First(message => message.Contents
            .OfType<TextContent>().Any(content => content.Text == "看新图"));
        Assert.Single(recentUser.Contents.OfType<DataContent>());
        ChatMessage oldUser = restored.First(message => message.Contents
            .OfType<TextContent>().Any(content => content.Text == "看旧图"));
        Assert.Empty(oldUser.Contents.OfType<DataContent>());
        Assert.Contains(
            oldUser.Contents.OfType<TextContent>(),
            content => content.Text.Contains("Content is not included", StringComparison.Ordinal));
        // 窗口外的旧图片不再读取对象存储。
        Assert.Equal(1, objects.ReadCount);
    }

    [Fact]
    public async Task CreateUserMessageAsync_MultimodalImage_SingleDescriptorWithoutNotIncludedText()
    {
        RecordingFileAssetRepository repository = new();
        RecordingFileObjectStore objects = new();
        FileAsset asset = new()
        {
            FileId = "user-image",
            TenantId = "tenant-a",
            OwnerUserId = "user-a",
            FileName = "photo.png",
            MediaType = "image/png",
            Length = 2,
            Sha256 = "sha",
            ObjectKey = $"files/tenants/{FileObjectTenantScope.CreatePartition("tenant-a")}/users/user-a/user-image",
            Source = FileAssetSource.UserUpload,
            State = FileAssetState.Ready,
            CreatedAt = DateTimeOffset.UtcNow
        };
        repository.Assets[asset.FileId] = asset;
        repository.References.Add("conversation-a:user-image");
        objects.ContentsByKey[asset.ObjectKey] = [0x89, 0x50];
        FileAssetService service = new(
            repository,
            objects,
            Options.Create(new FileAssetOptions
            {
                Enabled = true,
                MaxFileSizeBytes = 1024,
                MaxInlineImageBytes = 16,
                MaxInlineImageCount = 1
            }));
        PlatformChatHistory history = new(
            new PlatformChatHistoryContext(
                new ConversationContext("conversation-a", "tenant-a", "user-a", "agent-a", null, ConversationType.User),
                "model-a",
                "describe the image",
                [asset],
                SupportsMultimodal: true),
            new FileAssetExecutionContext(),
            conversationLock: null!,
            store: null!,
            NullLogger<PlatformChatHistory>.Instance,
            service,
            new NoopImageOptimizer(),
            Options.Create(new FileAssetOptions()));

        ChatMessage message = await history.CreateUserMessageAsync(CancellationToken.None);

        DataContent image = Assert.Single(message.Contents.OfType<DataContent>());
        Assert.Equal("image/png", image.MediaType);
        TextContent descriptor = Assert.Single(
            message.Contents.OfType<TextContent>(),
            content => content.Text.Contains("[File:", StringComparison.Ordinal));
        Assert.Contains("Image content is attached", descriptor.Text);
        Assert.DoesNotContain(
            message.Contents.OfType<TextContent>(),
            content => content.Text.Contains("Content is not included", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CreateUserMessageAsync_TextModel_KeepsSingleToolInstructionDescriptor()
    {
        RecordingFileAssetRepository repository = new();
        RecordingFileObjectStore objects = new();
        FileAsset asset = new()
        {
            FileId = "user-image",
            TenantId = "tenant-a",
            OwnerUserId = "user-a",
            FileName = "photo.png",
            MediaType = "image/png",
            Length = 2,
            Sha256 = "sha",
            ObjectKey = $"files/tenants/{FileObjectTenantScope.CreatePartition("tenant-a")}/users/user-a/user-image",
            Source = FileAssetSource.UserUpload,
            State = FileAssetState.Ready,
            CreatedAt = DateTimeOffset.UtcNow
        };
        repository.Assets[asset.FileId] = asset;
        repository.References.Add("conversation-a:user-image");
        FileAssetService service = new(
            repository,
            objects,
            Options.Create(new FileAssetOptions
            {
                Enabled = true,
                MaxFileSizeBytes = 1024,
                MaxInlineImageBytes = 16,
                MaxInlineImageCount = 1
            }));
        PlatformChatHistory history = new(
            new PlatformChatHistoryContext(
                new ConversationContext("conversation-a", "tenant-a", "user-a", "agent-a", null, ConversationType.User),
                "model-a",
                "describe the image",
                [asset],
                SupportsMultimodal: false),
            new FileAssetExecutionContext(),
            conversationLock: null!,
            store: null!,
            NullLogger<PlatformChatHistory>.Instance,
            service,
            new NoopImageOptimizer(),
            Options.Create(new FileAssetOptions()));

        ChatMessage message = await history.CreateUserMessageAsync(CancellationToken.None);

        Assert.Empty(message.Contents.OfType<DataContent>());
        TextContent descriptor = Assert.Single(
            message.Contents.OfType<TextContent>(),
            content => content.Text.Contains("[File:", StringComparison.Ordinal));
        Assert.Contains("Content is not included", descriptor.Text);
        Assert.Equal(0, objects.ReadCount);
    }

    [Fact]
    public async Task CreateUserMessageAsync_TextOnlyModel_LogsWarningAndTellsModelTheTruth()
    {
        RecordingFileAssetRepository repository = new();
        RecordingFileObjectStore objects = new();
        FileAsset asset = new()
        {
            FileId = "user-image",
            TenantId = "tenant-a",
            OwnerUserId = "user-a",
            FileName = "photo.png",
            MediaType = "image/png",
            Length = 2,
            Sha256 = "sha",
            ObjectKey = $"files/tenants/{FileObjectTenantScope.CreatePartition("tenant-a")}/users/user-a/user-image",
            Source = FileAssetSource.UserUpload,
            State = FileAssetState.Ready,
            CreatedAt = DateTimeOffset.UtcNow
        };
        repository.Assets[asset.FileId] = asset;
        repository.References.Add("conversation-a:user-image");
        FileAssetService service = new(
            repository,
            objects,
            Options.Create(new FileAssetOptions
            {
                Enabled = true,
                MaxFileSizeBytes = 1024,
                MaxInlineImageBytes = 16,
                MaxInlineImageCount = 1
            }));
        RecordingLogger logger = new();
        PlatformChatHistory history = new(
            new PlatformChatHistoryContext(
                new ConversationContext("conversation-a", "tenant-a", "user-a", "agent-a", null, ConversationType.User),
                "model-a",
                "describe the image",
                [asset],
                SupportsMultimodal: false),
            new FileAssetExecutionContext(),
            conversationLock: null!,
            store: null!,
            logger,
            service,
            new NoopImageOptimizer(),
            Options.Create(new FileAssetOptions()));

        ChatMessage message = await history.CreateUserMessageAsync(CancellationToken.None);

        Assert.Empty(message.Contents.OfType<DataContent>());
        TextContent descriptor = Assert.Single(
            message.Contents.OfType<TextContent>(),
            content => content.Text.Contains("[File:", StringComparison.Ordinal));
        // 模型收到的描述符必须如实说明图片没有发送，而不是引导它用工具兜底后
        // 自我脑补"不支持图像输入"。
        Assert.Contains("text-only", descriptor.Text);
        Assert.Contains("was not sent to the model", descriptor.Text);
        Assert.Contains(
            logger.Warnings,
            warning => warning.Contains("Image attachments skipped", StringComparison.Ordinal)
                && warning.Contains("text-only", StringComparison.Ordinal)
                && warning.Contains("ImageCount=1", StringComparison.Ordinal));
        Assert.Equal(0, objects.ReadCount);
    }

    [Fact]
    public async Task CreateUserMessageAsync_MultimodalOverSizeLimit_LogsAggregateWarning()
    {
        RecordingFileAssetRepository repository = new();
        RecordingFileObjectStore objects = new();
        FileAsset asset = new()
        {
            FileId = "user-image",
            TenantId = "tenant-a",
            OwnerUserId = "user-a",
            FileName = "photo.png",
            MediaType = "image/png",
            Length = 64,
            Sha256 = "sha",
            ObjectKey = $"files/tenants/{FileObjectTenantScope.CreatePartition("tenant-a")}/users/user-a/user-image",
            Source = FileAssetSource.UserUpload,
            State = FileAssetState.Ready,
            CreatedAt = DateTimeOffset.UtcNow
        };
        repository.Assets[asset.FileId] = asset;
        repository.References.Add("conversation-a:user-image");
        FileAssetService service = new(
            repository,
            objects,
            Options.Create(new FileAssetOptions
            {
                Enabled = true,
                MaxFileSizeBytes = 1024,
                MaxInlineImageBytes = 16,
                MaxInlineImageCount = 1
            }));
        RecordingLogger logger = new();
        PlatformChatHistory history = new(
            new PlatformChatHistoryContext(
                new ConversationContext("conversation-a", "tenant-a", "user-a", "agent-a", null, ConversationType.User),
                "model-a",
                "describe the image",
                [asset],
                SupportsMultimodal: true),
            new FileAssetExecutionContext(),
            conversationLock: null!,
            store: null!,
            logger,
            service,
            new NoopImageOptimizer(),
            Options.Create(new FileAssetOptions { MaxInlineImageBytes = 16, MaxInlineImageCount = 1 }));

        ChatMessage message = await history.CreateUserMessageAsync(CancellationToken.None);

        // 超过内联大小上限：不内联、不读对象存储，但必须留下可定位的告警。
        Assert.Empty(message.Contents.OfType<DataContent>());
        Assert.Equal(0, objects.ReadCount);
        Assert.Contains(
            logger.Warnings,
            warning => warning.Contains("Image attachments skipped over inline limits", StringComparison.Ordinal)
                && warning.Contains("OverSizeLimit=1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InlineReads_BothPaths_RouteThroughImageOptimizer()
    {
        RecordingFileAssetRepository repository = new();
        RecordingFileObjectStore objects = new();
        FileAsset asset = new()
        {
            FileId = "user-image",
            TenantId = "tenant-a",
            OwnerUserId = "user-a",
            FileName = "photo.png",
            MediaType = "image/png",
            Length = 2,
            Sha256 = "sha",
            ObjectKey = $"files/tenants/{FileObjectTenantScope.CreatePartition("tenant-a")}/users/user-a/user-image",
            Source = FileAssetSource.UserUpload,
            State = FileAssetState.Ready,
            CreatedAt = DateTimeOffset.UtcNow
        };
        repository.Assets[asset.FileId] = asset;
        repository.References.Add("conversation-a:user-image");
        objects.ContentsByKey[asset.ObjectKey] = [0x89, 0x50];
        FileAssetService service = new(
            repository,
            objects,
            Options.Create(new FileAssetOptions
            {
                Enabled = true,
                MaxFileSizeBytes = 1024,
                MaxInlineImageBytes = 16,
                MaxInlineImageCount = 1
            }));
        var optimizer = new RecordingImageOptimizer();
        PlatformChatHistory history = new(
            new PlatformChatHistoryContext(
                new ConversationContext("conversation-a", "tenant-a", "user-a", "agent-a", null, ConversationType.User),
                "model-a",
                "describe the image",
                [asset],
                SupportsMultimodal: true),
            new FileAssetExecutionContext(),
            conversationLock: null!,
            store: null!,
            NullLogger<PlatformChatHistory>.Instance,
            service,
            optimizer,
            Options.Create(new FileAssetOptions()));

        ConversationMessage stored = ConversationSessionStore.Message(
            1,
            "user",
            "look at this",
            fileIds: [asset.FileId]);
        await history.BuildHistoryAsync([stored], CancellationToken.None);
        await history.CreateUserMessageAsync(CancellationToken.None);

        Assert.Equal(2, optimizer.OptimizedFileIds.Count(fileId => fileId == asset.FileId));
    }

    [Fact]
    public async Task CompleteAsync_StagedTitle_PersistsTitleWithoutAdvancingVersion()
    {
        InMemoryConversationStore store = new(new TitleUserContext());
        await using PlatformChatHistory history = CreateTitleHistory(store);
        await history.LoadAsync(CancellationToken.None);

        Assert.Equal(new string('a', 49), history.StageTitle(new string('a', 49) + "😀"));
        history.StageTitle("  Credential refresh tokens  ");
        history.StageCompletion([new(ChatRole.Assistant, "ok")]);
        await history.CompleteAsync(null, "model-a", CancellationToken.None);

        ConversationRecord? record = await store.GetRecordAsync("tenant-a", "conversation-title");
        Assert.NotNull(record);
        Assert.Equal(ConversationStatus.Completed, record.Status);
        Assert.Equal("Credential refresh tokens", record.Title);
        // 创建 1 + 追加消息 1 + 状态 1：标题不推进版本，本轮产出的检查点仍然有效。
        Assert.Equal(3, record.Version);
        Assert.Equal("3:", history.Checkpoint);
    }

    [Fact]
    public async Task CompleteAsync_TitleWriteFails_KeepsCompletedTurnAndLogsWarning()
    {
        InMemoryConversationStore inner = new(new TitleUserContext());
        Mock<IConversationStore> store = new();
        store.Setup(item => item.GetRecordAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<string, string, CancellationToken>(inner.GetRecordAsync);
        store.Setup(item => item.GetHeaderAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<string, string, CancellationToken>(inner.GetHeaderAsync);
        store.Setup(item => item.CreateAsync(It.IsAny<ConversationRecord>(), It.IsAny<CancellationToken>()))
            .Returns<ConversationRecord, CancellationToken>(inner.CreateAsync);
        store.Setup(item => item.AppendMessagesAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyList<ConversationMessage>>(), It.IsAny<CancellationToken>()))
            .Returns<string, string, int, IReadOnlyList<ConversationMessage>, CancellationToken>(inner.AppendMessagesAsync);
        store.Setup(item => item.UpdateStatusAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ConversationStatus>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns<string, string, ConversationStatus, int, CancellationToken>(inner.UpdateStatusAsync);
        store.Setup(item => item.UpdateTitleAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Title write failed."));
        RecordingLogger logger = new();
        await using PlatformChatHistory history = CreateTitleHistory(store.Object, logger);
        await history.LoadAsync(CancellationToken.None);

        history.StageTitle("Credential refresh tokens");
        history.StageCompletion([new(ChatRole.Assistant, "ok")]);
        await history.CompleteAsync(null, "model-a", CancellationToken.None);

        ConversationRecord? record = await inner.GetRecordAsync("tenant-a", "conversation-title");
        Assert.NotNull(record);
        Assert.Equal(ConversationStatus.Completed, record.Status);
        Assert.Equal("首条用户消息", record.Title);
        Assert.Single(logger.Warnings);
    }

    [Fact]
    public async Task PersistFailureAsync_StagedTitle_PersistsTitleWithInterruptedTurn()
    {
        InMemoryConversationStore store = new(new TitleUserContext());
        await using PlatformChatHistory history = CreateTitleHistory(store);
        await history.LoadAsync(CancellationToken.None);

        history.LlmProfileId = "profile-a";
        history.ContextWindow = new(200, 1000, "usage");
        history.StageTitle("Production 500 errors");
        await history.PersistFailureAsync(new InvalidOperationException("Runtime failed."));

        ConversationRecord? record = await store.GetRecordAsync("tenant-a", "conversation-title");
        Assert.NotNull(record);
        Assert.Equal(ConversationStatus.Failed, record.Status);
        Assert.Equal("Production 500 errors", record.Title);
        Assert.Equal("profile-a", record.Messages.Last().Metadata?.LlmProfileId);
        Assert.Equal(history.ContextWindow, record.Messages.Last().Metadata?.ContextWindow);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CancelAfterLeaseExpiry_RequiresNewLeaseAndUnchangedVersion(bool newerVersion, bool busy)
    {
        InMemoryConversationStore store = new(new TitleUserContext());
        var locks = new InMemoryConversationLock();
        IConversationLockHandle? current = null;
        var provider = new Mock<IConversationLock>();
        provider.Setup(p => p.TryAcquireAsync("tenant-a", "conversation-title", It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns(async () => current = await locks.TryAcquireAsync("tenant-a", "conversation-title", TimeSpan.FromSeconds(30)));

        await using var history = CreateTitleHistory(store, conversationLock: provider.Object);
        await history.LoadAsync(default);
        Assert.NotNull(current);
        await current.DisposeAsync();
        await using var other = busy
            ? await locks.TryAcquireAsync("tenant-a", "conversation-title", TimeSpan.FromSeconds(30))
            : null;
        if (newerVersion)
            Assert.True(await store.UpdateStatusAsync("tenant-a", "conversation-title", ConversationStatus.Completed, 1));
        if (busy || newerVersion)
        {
            await Assert.ThrowsAsync<OpenAgent.Contracts.Security.AgentException>(
                () => history.PersistFailureAsync(new OperationCanceledException()));
        }
        else
        {
            await history.PersistFailureAsync(new OperationCanceledException());
        }

        Assert.False(current?.IsHeld ?? false);
        Assert.Equal(busy, other?.IsHeld ?? false);
        var record = Assert.IsType<ConversationRecord>(await store.GetRecordAsync("tenant-a", "conversation-title"));
        var expected = busy ? ConversationStatus.Running
            : newerVersion ? ConversationStatus.Completed : ConversationStatus.Cancelled;
        Assert.Equal(expected, record.Status);
        Assert.Equal(busy || newerVersion ? 0 : 2, record.MessageCount);
    }

    private static PlatformChatHistory CreateTitleHistory(IConversationStore store, ILogger<PlatformChatHistory>? logger = null,
        IConversationLock? conversationLock = null) => new(
        new PlatformChatHistoryContext(
            new ConversationContext("conversation-title", "tenant-a", "user-a", "agent-a", "trace-title", ConversationType.User),
            "model-a",
            "首条用户消息",
            [],
            SupportsMultimodal: false),
        new FileAssetExecutionContext(),
        conversationLock ?? new InMemoryConversationLock(),
        new ConversationSessionStore(store, Options.Create(new ConversationStoreOptions())),
        logger ?? NullLogger<PlatformChatHistory>.Instance,
        null!,
        new NoopImageOptimizer(),
        Options.Create(new FileAssetOptions()));

    private sealed class TitleUserContext : OpenAgent.Contracts.Security.ICurrentUserContext
    {
        public string UserId => "user-a";
        public string? TenantId => "tenant-a";
        public bool IsAuthenticated => true;
        public IReadOnlyList<string> Roles => [];
        public bool IsInRole(string role) => false;
    }

    private sealed class NoopImageOptimizer : InlineImageOptimizer
    {
        public NoopImageOptimizer() : base(Microsoft.Extensions.Options.Options.Create(new FileAssetOptions()))
        {
        }

        public override byte[] Optimize(FileAsset asset, byte[] data) => data;    }

    private sealed class RecordingImageOptimizer : InlineImageOptimizer
    {
        private readonly List<string> _fileIds = [];

        public RecordingImageOptimizer() : base(Microsoft.Extensions.Options.Options.Create(new FileAssetOptions()))
        {
        }

        public IEnumerable<string> OptimizedFileIds => _fileIds;

        public override byte[] Optimize(FileAsset asset, byte[] data)
        {
            _fileIds.Add(asset.FileId);
            return data;
        }
    }

    private sealed class RecordingLogger : ILogger<PlatformChatHistory>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
