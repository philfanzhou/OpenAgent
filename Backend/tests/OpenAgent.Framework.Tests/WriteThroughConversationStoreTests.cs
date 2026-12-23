using Microsoft.Extensions.Logging.Abstractions;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Security;
using Xunit;
using Moq;

namespace OpenAgent.Framework.Tests;

public sealed class WriteThroughConversationStoreTests
{
    [Fact]
    public async Task GetMetadata_DoesNotLoadOrWarmFullConversationCache()
    {
        Mock<IConversationStore> durable = new(MockBehavior.Strict);
        Mock<IConversationCache> cache = new(MockBehavior.Strict);
        ConversationMetadata metadata = new("user", "agent", false);
        durable.Setup(item => item.GetMetadataAsync("tenant", "conversation", It.IsAny<CancellationToken>())).ReturnsAsync(metadata);
        WriteThroughConversationStore store = new(durable.Object, cache.Object, new FakeUserContext(), NullLogger<WriteThroughConversationStore>.Instance);
        Assert.Same(metadata, await store.GetMetadataAsync("tenant", "conversation"));
        durable.Verify(item => item.GetMetadataAsync("tenant", "conversation", It.IsAny<CancellationToken>()), Times.Once);
        durable.VerifyNoOtherCalls();
        cache.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AppendMessagesAsync_WithoutStatus_EvictsOldCopyAndReloadsOnDemand()
    {
        var durable = new FakeConversationStore();
        var cache = new FakeConversationCache();
        var store = new WriteThroughConversationStore(
            durable,
            cache,
            new FakeUserContext(),
            NullLogger<WriteThroughConversationStore>.Instance);
        ConversationRecord conversation = new()
        {
            ConversationId = "conversation-1",
            TenantId = "tenant-1",
            UserId = "user-1",
            AgentId = "agent-1",
            Version = 1
        };

        Assert.True(await store.CreateAsync(conversation));
        AppendResult append = await store.AppendMessagesAsync(
            "tenant-1",
            "conversation-1",
            1,
            [new ConversationMessage
            {
                MessageId = "message-1",
                Sequence = 1,
                Role = "user",
                Content = "hello"
            }]);

        Assert.True(append.Success);
        Assert.Equal(2, durable.Record.Version);
        Assert.Null(cache.Record);
        Assert.Equal(0, durable.GetRecordCalls);
        Assert.Equal(2, (await store.GetRecordAsync("tenant-1", "conversation-1"))!.Version);
        Assert.Equal("hello", Assert.Single(cache.Record!.Messages).Content);
        Assert.Equal(2, cache.Record.Version);
    }

    [Theory]
    [InlineData(ConversationStatus.Completed)]
    [InlineData(ConversationStatus.Failed)]
    [InlineData(ConversationStatus.Cancelled)]
    public async Task AppendAndFinalize_LongHistory_RefreshesOnlyAfterTerminalStatus(ConversationStatus status)
    {
        FakeConversationStore durable = new();
        durable.Record.Messages = Enumerable.Range(1, 1000).Select(i => new ConversationMessage
        {
            MessageId = $"message-{i}", Sequence = i, Role = "user", Content = "history"
        }).ToList();
        durable.Record.MessageCount = durable.Record.Messages.Count;
        FakeConversationCache cache = new() { Record = Clone(durable.Record) };
        WriteThroughConversationStore store = new(
            durable, cache, new FakeUserContext(), NullLogger<WriteThroughConversationStore>.Instance);

        var append = await store.AppendMessagesAsync("tenant-1", "conversation-1", 1,
            [new() { MessageId = "reply", Sequence = 1001, Role = "assistant", Content = "reply" }]);
        Assert.True(append.Success);
        Assert.Equal(0, durable.GetRecordCalls);
        Assert.True(await store.UpdateStatusAsync("tenant-1", "conversation-1", status, append.NewVersion));

        Assert.Equal(1, durable.GetRecordCalls);
        Assert.Equal(1, cache.SetCalls);
        Assert.Equal(1001, cache.Record!.Messages.Count);
        Assert.Equal(status, cache.Record.Status);
        Assert.Equal(3, cache.Record.Version);
    }

    [Theory]
    [InlineData("read")]
    [InlineData("cancelled-read")]
    [InlineData("cache-write")]
    [InlineData("missing")]
    public async Task Finalize_RefreshFails_PreservesCommitAndInvalidatesStaleCopy(string failure)
    {
        FakeConversationStore durable = new();
        FakeConversationCache cache = new() { ThrowOnSet = failure == "cache-write" };
        WriteThroughConversationStore store = new(
            durable, cache, new FakeUserContext(), NullLogger<WriteThroughConversationStore>.Instance);

        var append = await store.AppendMessagesAsync("tenant-1", "conversation-1", 1,
            [new() { MessageId = "response", Sequence = 1, Role = "assistant", Content = "saved" }]);
        Assert.True(append.Success);
        cache.Record = Clone(durable.Record); // A concurrent read repopulated the intermediate version.
        durable.ReadError = failure switch
        {
            "read" => new IOException("refresh failed"),
            "cancelled-read" => new OperationCanceledException(),
            _ => null
        };
        durable.AllowRead = failure != "missing";

        Assert.True(await store.UpdateStatusAsync("tenant-1", "conversation-1", ConversationStatus.Completed, append.NewVersion));
        Assert.Equal(3, durable.Record.Version);
        Assert.Equal(ConversationStatus.Completed, durable.Record.Status);
        Assert.Equal("saved", Assert.Single(durable.Record.Messages).Content);
        Assert.Null(cache.Record);
        Assert.Equal(1, durable.GetRecordCalls);
        if (failure == "read")
        {
            // A primary read failure must still reach its caller.
            await Assert.ThrowsAsync<IOException>(() => store.GetRecordAsync("tenant-1", "conversation-1"));
        }
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("status")]
    [InlineData("title")]
    [InlineData("summary")]
    public async Task Read_EvictionAndWriteFailed_DoesNotServeStaleSnapshot(string change)
    {
        FakeConversationStore durable = new();
        FakeConversationCache cache = new() { Record = Clone(durable.Record), ThrowOnRemove = true, ThrowOnSet = true };
        WriteThroughConversationStore store = new(
            durable, cache, new FakeUserContext(), NullLogger<WriteThroughConversationStore>.Instance);

        bool committed = change switch
        {
            "deleted" => await store.SoftDeleteAsync("tenant-1", "conversation-1"),
            "status" => await store.UpdateStatusAsync("tenant-1", "conversation-1", ConversationStatus.Completed, 1),
            "title" => await store.UpdateTitleAsync("tenant-1", "conversation-1", "new title"),
            _ => await store.RecordCompressionAsync("tenant-1", "conversation-1", new ContextSummary
            {
                CompressionId = "summary", Strategy = "test", Trigger = "Manual", Status = "Succeeded"
            })
        };

        Assert.True(committed);
        Assert.NotNull(cache.Record);
        Assert.Equal(1, cache.Record.Version);
        var read = await store.GetRecordAsync("tenant-1", "conversation-1");
        if (change == "deleted")
        {
            Assert.Null(read);
            return;
        }
        Assert.NotNull(read);
        Assert.NotSame(cache.Record, read);
        Assert.Equal(durable.Record.Status, read.Status);
        Assert.Equal(durable.Record.Title, read.Title);
        Assert.Equal(durable.Record.ContextSummaries.Count, read.ContextSummaries.Count);
    }

    [Fact]
    public async Task UpdateTitle_WritesDurableTitleThenRefreshesHotCacheWithoutAdvancingVersion()
    {
        FakeConversationStore durable = new();
        FakeConversationCache cache = new();
        WriteThroughConversationStore store = new(
            durable,
            cache,
            new FakeUserContext(),
            NullLogger<WriteThroughConversationStore>.Instance);

        Assert.True(await store.UpdateTitleAsync("tenant-1", "conversation-1", "Credential refresh tokens"));

        Assert.Equal("Credential refresh tokens", durable.Record.Title);
        // 读走缓存记录的会话详情必须看到新标题；版本保持不变。
        Assert.Equal("Credential refresh tokens", cache.Record!.Title);
        Assert.Equal(cache.Record.Version, durable.Record.Version);
        Assert.Equal(1, durable.GetRecordCalls);
    }

    [Fact]
    public async Task GetRecord_ValidatesHeaderWithoutReadingFullHistoryAndPagedReadsBypassCache()
    {
        var durable = new FakeConversationStore();
        var cache = new FakeConversationCache
        {
            Record = new ConversationRecord
            {
                ConversationId = "conversation-1",
                TenantId = "tenant-1",
                UserId = "user-1",
                AgentId = "agent-1",
                MessageCount = 2,
                Messages =
                [
                    new ConversationMessage { MessageId = "message-1", Sequence = 1, Role = "user", Content = "first" },
                    new ConversationMessage { MessageId = "message-2", Sequence = 2, Role = "assistant", Content = "last" }
                ]
            }
        };
        var store = new WriteThroughConversationStore(
            durable,
            cache,
            new FakeUserContext(),
            NullLogger<WriteThroughConversationStore>.Instance);

        Assert.True(await durable.CreateAsync(cache.Record));
        ConversationRecord? record = await store.GetRecordAsync("tenant-1", "conversation-1");

        Assert.Same(cache.Record, record);
        Assert.Equal("last", Assert.Single(await store.GetMessagesAsync("tenant-1", "conversation-1", 1)).Content);
        Assert.Equal("first", Assert.Single(await store.GetMessagesPagedAsync("tenant-1", "conversation-1", 0, 1)).Content);
        Assert.Equal(0, durable.GetRecordCalls);
        Assert.Equal(1, durable.GetHeaderCalls);
        Assert.Equal(1, cache.GetCalls);
    }

    [Theory]
    [InlineData("user-2", "tenant-1", "conversation-1", false)]
    [InlineData("USER-1", "tenant-1", "conversation-1", false)]
    [InlineData(null, "tenant-1", "conversation-1", false)]
    [InlineData("", "tenant-1", "conversation-1", false)]
    [InlineData("user-1", "tenant-2", "conversation-1", false)]
    [InlineData("user-1", "tenant-1", "conversation-2", false)]
    [InlineData("user-1", "tenant-1", "conversation-1", true)]
    public async Task Reads_InvalidCachedRecord_FallBackWithoutExposingCachedMessages(
        string? userId, string tenantId, string conversationId, bool deleted)
    {
        FakeConversationStore durable = new() { AllowRead = false };
        FakeConversationCache cache = new()
        {
            Record = new ConversationRecord
            {
                ConversationId = conversationId,
                TenantId = tenantId,
                UserId = userId!,
                IsDeletedByUser = deleted,
                Messages = [new ConversationMessage { MessageId = "secret", Sequence = 1, Role = "user", Content = "private" }]
            }
        };
        WriteThroughConversationStore store = new(
            durable, cache, new FakeUserContext(), NullLogger<WriteThroughConversationStore>.Instance);

        Assert.Null(await store.GetRecordAsync("tenant-1", "conversation-1"));
        Assert.Empty(await store.GetMessagesAsync("tenant-1", "conversation-1", 10));
        Assert.Empty(await store.GetMessagesPagedAsync("tenant-1", "conversation-1", 0, 10));
        Assert.Equal(1, durable.GetRecordCalls);
        Assert.Equal(0, cache.SetCalls);
    }

    [Theory]
    [InlineData("user-2", "tenant-1", true)]
    [InlineData("USER-1", "tenant-1", true)]
    [InlineData(null, "tenant-1", true)]
    [InlineData("", "tenant-1", true)]
    [InlineData(" ", "tenant-1", true)]
    [InlineData("user-1", "tenant-2", true)]
    [InlineData("user-1", "TENANT-1", true)]
    [InlineData("user-1", null, true)]
    [InlineData("user-1", "", true)]
    [InlineData("user-1", " ", true)]
    [InlineData("user-1", "tenant-1", false)]
    public async Task Reads_UntrustedOrForeignIdentity_DoNotUseOwnersHotCache(
        string? userId, string? tenantId, bool authenticated)
    {
        FakeConversationStore durable = new() { AllowRead = false };
        FakeConversationCache cache = new()
        {
            Record = new ConversationRecord
            {
                ConversationId = "conversation-1",
                TenantId = "tenant-1",
                UserId = "user-1",
                Messages = [new ConversationMessage { MessageId = "secret", Sequence = 1, Role = "user", Content = "private" }]
            }
        };
        FakeUserContext identity = new() { UserId = userId!, TenantId = tenantId, IsAuthenticated = authenticated };
        WriteThroughConversationStore store = new(
            durable, cache, identity, NullLogger<WriteThroughConversationStore>.Instance);

        Assert.Null(await store.GetRecordAsync("tenant-1", "conversation-1"));
        Assert.Empty(await store.GetMessagesAsync("tenant-1", "conversation-1", 10));
        Assert.Empty(await store.GetMessagesPagedAsync("tenant-1", "conversation-1", 0, 10));
        Assert.Equal(0, cache.SetCalls);
    }

    [Fact]
    public async Task Reads_CacheFailure_RetainDurableAuthorizationDenial()
    {
        FakeConversationStore durable = new() { AllowRead = false };
        FakeConversationCache cache = new() { ThrowOnGet = true };
        WriteThroughConversationStore store = new(
            durable, cache, new FakeUserContext(), NullLogger<WriteThroughConversationStore>.Instance);

        Assert.Null(await store.GetRecordAsync("tenant-1", "conversation-1"));
        Assert.Empty(await store.GetMessagesAsync("tenant-1", "conversation-1", 10));
        Assert.Empty(await store.GetMessagesPagedAsync("tenant-1", "conversation-1", 0, 10));
        Assert.Equal(0, cache.SetCalls);
    }

    [Fact]
    public async Task Mutations_DurableRejection_DoNotWarmReplaceOrRemoveHotCache()
    {
        FakeConversationStore durable = new() { AllowWrite = false };
        FakeConversationCache cache = new();
        WriteThroughConversationStore store = new(
            durable, cache, new FakeUserContext(), NullLogger<WriteThroughConversationStore>.Instance);

        Assert.False(await store.CreateAsync(new ConversationRecord
        {
            ConversationId = "conversation-1", TenantId = "tenant-1", UserId = "user-1"
        }));
        Assert.False((await store.AppendMessagesAsync("tenant-1", "conversation-1", 1, [])).Success);
        foreach (ConversationStatus status in Enum.GetValues<ConversationStatus>())
        {
            Assert.False(await store.UpdateStatusAsync("tenant-1", "conversation-1", status, 1));
        }
        Assert.False(await store.UpdateTitleAsync("tenant-1", "conversation-1", "unauthorized"));
        Assert.False(await store.SoftDeleteAsync("tenant-1", "conversation-1"));
        Assert.False(await store.RecordCompressionAsync("tenant-1", "conversation-1", new ContextSummary
        {
            CompressionId = "unauthorized", Strategy = "test", Trigger = "Manual", Status = "Succeeded"
        }));

        Assert.Equal(0, durable.GetRecordCalls);
        Assert.Equal(0, cache.SetCalls);
        Assert.Equal(0, cache.RemoveCalls);
    }

    private sealed class FakeUserContext : ICurrentUserContext
    {
        public string UserId { get; init; } = "user-1";
        public string? TenantId { get; init; } = "tenant-1";
        public bool IsAuthenticated { get; init; } = true;
        public IReadOnlyList<string> Roles => [];
        public bool IsInRole(string role) => false;
    }

    private sealed class FakeConversationCache : IConversationCache
    {
        public ConversationRecord? Record { get; set; }
        public bool ThrowOnGet { get; init; }
        public bool ThrowOnSet { get; init; }
        public bool ThrowOnRemove { get; init; }
        public int GetCalls { get; private set; }
        public int SetCalls { get; private set; }
        public int RemoveCalls { get; private set; }

        public Task<ConversationRecord?> GetAsync(string tenantId, string conversationId, CancellationToken cancellationToken = default)
        {
            GetCalls++;
            return ThrowOnGet ? throw new InvalidOperationException("Cache unavailable") : Task.FromResult(Record);
        }

        public Task SetAsync(ConversationRecord record, CancellationToken cancellationToken = default)
        {
            if (ThrowOnSet) throw new IOException("Cache unavailable");
            Record = Clone(record);
            SetCalls += 1;
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string tenantId, string conversationId, CancellationToken cancellationToken = default)
        {
            if (ThrowOnRemove) throw new IOException("Cache unavailable");
            Record = null;
            RemoveCalls += 1;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeConversationStore : IConversationStore
    {
        public ConversationRecord Record { get; private set; } = new()
        {
            ConversationId = "conversation-1",
            TenantId = "tenant-1",
            UserId = "user-1"
        };
        public int GetRecordCalls { get; private set; }
        public int GetHeaderCalls { get; private set; }
        public Exception? ReadError { get; set; }
        public bool AllowRead { get; set; } = true;
        public bool AllowWrite { get; init; } = true;

        public Task<bool> CreateAsync(ConversationRecord record, CancellationToken cancellationToken = default)
        {
            if (!AllowWrite)
            {
                return Task.FromResult(false);
            }
            Record = Clone(record);
            return Task.FromResult(true);
        }

        public Task<AppendResult> AppendMessagesAsync(
            string tenantId, string conversationId, int expectedVersion, IReadOnlyList<ConversationMessage> messages,
            CancellationToken cancellationToken = default)
        {
            if (!AllowWrite)
            {
                return Task.FromResult(AppendResult.Conflict("conversation-not-found"));
            }
            Record.Messages.AddRange(messages);
            Record.Version += 1;
            Record.MessageCount = Record.Messages.Count;
            return Task.FromResult(AppendResult.Ok(Record.Version, Record.MessageCount));
        }

        public Task<ConversationMetadata?> GetMetadataAsync(string tenantId, string conversationId, CancellationToken cancellationToken = default) =>
            Task.FromResult<ConversationMetadata?>(new(Record.UserId, Record.AgentId, Record.IsDeletedByUser));

        public Task<ConversationHeader?> GetHeaderAsync(string tenantId, string conversationId, CancellationToken cancellationToken = default)
        {
            GetHeaderCalls++;
            return Task.FromResult(AllowRead && !Record.IsDeletedByUser ? ConversationHeader.FromRecord(Record) : null);
        }

        public Task<ConversationRecord?> GetRecordAsync(string tenantId, string conversationId, CancellationToken cancellationToken = default)
        {
            GetRecordCalls += 1;
            if (ReadError != null) return Task.FromException<ConversationRecord?>(ReadError);
            return Task.FromResult<ConversationRecord?>(AllowRead && !Record.IsDeletedByUser ? Clone(Record) : null);
        }

        public Task<IReadOnlyList<ConversationMessage>> GetMessagesAsync(string tenantId, string conversationId, int maxMessages, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ConversationMessage>>(AllowRead ? Record.Messages.TakeLast(maxMessages).ToArray() : []);

        public Task<IReadOnlyList<ConversationMessage>> GetMessagesPagedAsync(string tenantId, string conversationId, int skip, int take, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ConversationMessage>>(AllowRead ? Record.Messages.Skip(skip).Take(take).ToArray() : []);

        public Task<bool> UpdateStatusAsync(string tenantId, string conversationId, ConversationStatus status, int expectedVersion, CancellationToken cancellationToken = default)
        {
            if (!AllowWrite || expectedVersion != Record.Version) return Task.FromResult(false);
            Record.Status = status;
            Record.Version++;
            return Task.FromResult(true);
        }

        public Task<bool> UpdateTitleAsync(string tenantId, string conversationId, string title, CancellationToken cancellationToken = default)
        {
            if (!AllowWrite)
            {
                return Task.FromResult(false);
            }
            Record.Title = title;
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<ConversationRecord>> ListConversationsAsync(string tenantId, int skip, int take, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ConversationRecord>>([]);

        public Task<IReadOnlyList<ConversationRecord>> SearchConversationsAsync(string tenantId, string keyword, int skip, int take, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ConversationRecord>>([]);

        public Task<bool> SoftDeleteAsync(string tenantId, string conversationId, CancellationToken cancellationToken = default)
        {
            if (AllowWrite) Record.IsDeletedByUser = true;
            return Task.FromResult(AllowWrite);
        }

        public Task<bool> RecordCompressionAsync(
            string tenantId,
            string conversationId,
            ContextSummary summary,
            CancellationToken cancellationToken = default)
        {
            if (!AllowWrite)
            {
                return Task.FromResult(false);
            }
            Record.UpdatedAt = Record.UpdatedAt.AddSeconds(1);
            Record.ContextSummaries.Add(summary);
            return Task.FromResult(true);
        }
    }

    private static ConversationRecord Clone(ConversationRecord record) => new()
    {
        ConversationId = record.ConversationId,
        TenantId = record.TenantId,
        UserId = record.UserId,
        AgentId = record.AgentId,
        UpdatedAt = record.UpdatedAt,
        Status = record.Status,
        Version = record.Version,
        Title = record.Title,
        IsDeletedByUser = record.IsDeletedByUser,
        MessageCount = record.MessageCount,
        Messages = record.Messages.Select(message => new ConversationMessage
        {
            MessageId = message.MessageId,
            Sequence = message.Sequence,
            Role = message.Role,
            Content = message.Content
        }).ToList(),
        ContextSummaries = record.ContextSummaries.ToList()
    };
}
