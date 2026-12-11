using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Security;
using OpenAgent.Application.Conversation.Store;
using Xunit;

namespace OpenAgent.Application.Tests.Conversation;

public class InMemoryConversationStoreTests
{
    private static ICurrentUserContext UserContext(string userId = "u1") => new FakeUserContext(userId);

    private sealed class FakeUserContext(string userId) : ICurrentUserContext
    {
        public string UserId { get; set; } = userId;
        public string? TenantId { get; set; } = "t1";
        public bool IsAuthenticated { get; set; } = true;
        public IReadOnlyList<string> Roles => [];
        public bool IsInRole(string role) => false;
    }

    private static ConversationRecord CreateRecord(
        string tenantId = "t1",
        string conversationId = "c1",
        string userId = "u1",
        ConversationType type = ConversationType.User)
    {
        return new ConversationRecord
        {
            TenantId = tenantId,
            ConversationId = conversationId,
            UserId = userId,
            Type = type,
            AgentId = "a1"
        };
    }

    private static ConversationMessage CreateMessage(
        string messageId,
        int sequence,
        string role = "user",
        string content = "hello",
        string? idempotencyKey = null)
    {
        return new ConversationMessage
        {
            MessageId = messageId,
            Sequence = sequence,
            Role = role,
            Content = content,
            IdempotencyKey = idempotencyKey
        };
    }

    [Fact]
    public async Task CreateAsync_NewRecord_ReturnsTrue()
    {
        var store = new InMemoryConversationStore(UserContext());
        var result = await store.CreateAsync(CreateRecord());
        Assert.True(result);
    }

    [Fact]
    public async Task CreateAsync_Duplicate_ReturnsFalse()
    {
        var store = new InMemoryConversationStore(UserContext());
        await store.CreateAsync(CreateRecord());
        var second = await store.CreateAsync(CreateRecord());
        Assert.False(second);
    }

    [Fact]
    public async Task GetRecordAsync_Missing_ReturnsNull()
    {
        var store = new InMemoryConversationStore(UserContext());
        var result = await store.GetRecordAsync("t1", "missing");
        Assert.Null(result);
    }

    [Fact]
    public async Task GetRecordAsync_DifferentTenant_ReturnsNull()
    {
        var store = new InMemoryConversationStore(UserContext());
        Assert.True(await store.CreateAsync(CreateRecord()));

        ConversationRecord? result = await store.GetRecordAsync("t2", "c1");

        Assert.Null(result);
    }

    [Fact]
    public async Task AppendMessages_NewMessages_IncrementsVersionAndCount()
    {
        var store = new InMemoryConversationStore(UserContext());
        await store.CreateAsync(CreateRecord());

        var result = await store.AppendMessagesAsync(
            "t1", "c1", 1, new[] { CreateMessage("m1", 1) });

        Assert.True(result.Success);
        Assert.Equal(2, result.NewVersion);
        Assert.Equal(1, result.NewMessageCount);
    }

    [Fact]
    public async Task AppendMessages_VersionConflict_ReturnsConflict()
    {
        var store = new InMemoryConversationStore(UserContext());
        await store.CreateAsync(CreateRecord());

        var result = await store.AppendMessagesAsync(
            "t1", "c1", 999, new[] { CreateMessage("m1", 1) });

        Assert.False(result.Success);
        Assert.NotNull(result.ConflictReason);
    }

    [Fact]
    public async Task AppendMessages_IdempotencyKey_Deduplicates()
    {
        var store = new InMemoryConversationStore(UserContext());
        await store.CreateAsync(CreateRecord());

        await store.AppendMessagesAsync("t1", "c1", 1,
            new[] { CreateMessage("m1", 1, idempotencyKey: "idem-1") });

        var result = await store.AppendMessagesAsync("t1", "c1", 2,
            new[]
            {
                CreateMessage("m1b", 1, idempotencyKey: "idem-1"),
                CreateMessage("m2", 2, idempotencyKey: "idem-2")
            });

        Assert.True(result.Success);
        Assert.Equal(1, result.SkippedDuplicateCount);
        Assert.Equal(2, result.NewMessageCount);
    }

    [Fact]
    public async Task AppendMessagesAsync_RepeatedKeyInSameBatch_KeepsFirstMessageAndAllUnkeyedMessages()
    {
        var store = new InMemoryConversationStore(UserContext());
        await store.CreateAsync(CreateRecord());

        var result = await store.AppendMessagesAsync("t1", "c1", 1,
        [
            CreateMessage("first", 1, idempotencyKey: "key"),
            CreateMessage("repeated", 2, idempotencyKey: "KEY"),
            CreateMessage("unkeyed-1", 3),
            CreateMessage("unkeyed-2", 4)
        ]);

        Assert.Equal(1, result.SkippedDuplicateCount);
        Assert.Equal(3, result.NewMessageCount);
        var messages = await store.GetMessagesAsync("t1", "c1", 10);
        Assert.Equal(new[] { "first", "unkeyed-1", "unkeyed-2" }, messages.Select(m => m.MessageId));
    }

    [Fact]
    public async Task GetMessagesAsync_ReturnsLastNMessages()
    {
        var store = new InMemoryConversationStore(UserContext());
        await store.CreateAsync(CreateRecord());
        await store.AppendMessagesAsync("t1", "c1", 1, new[]
        {
            CreateMessage("m1", 1, content: "a"),
            CreateMessage("m2", 2, content: "b"),
            CreateMessage("m3", 3, content: "c"),
        });

        var messages = await store.GetMessagesAsync("t1", "c1", 2);

        Assert.Equal(2, messages.Count);
        Assert.Equal("b", messages[0].Content);
        Assert.Equal("c", messages[1].Content);
    }

    [Fact]
    public async Task ListConversations_ExcludesSoftDeleted()
    {
        var store = new InMemoryConversationStore(UserContext());
        await store.CreateAsync(CreateRecord(conversationId: "keep"));
        await store.CreateAsync(CreateRecord(conversationId: "drop"));
        await store.SoftDeleteAsync("t1", "drop");

        var list = await store.ListConversationsAsync("t1", 0, 10);

        Assert.Single(list);
        Assert.Equal("keep", list[0].ConversationId);
    }

    [Fact]
    public async Task SearchConversations_MatchesTitleAndContent()
    {
        var store = new InMemoryConversationStore(UserContext());
        await store.CreateAsync(CreateRecord(conversationId: "c1"));
        await store.AppendMessagesAsync("t1", "c1", 1,
            new[] { CreateMessage("m1", 1, content: "unique needle text") });

        var results = await store.SearchConversationsAsync("t1", "needle", 0, 10);

        Assert.Single(results);
    }

    [Fact]
    public async Task ListAndSearchConversations_ExcludeNonUserTypes()
    {
        var store = new InMemoryConversationStore(UserContext());
        await store.CreateAsync(CreateRecord(conversationId: "channel", type: ConversationType.Channel));
        await store.AppendMessagesAsync("t1", "channel", 1,
            new[] { CreateMessage("m1", 1, content: "channel needle") });
        await store.CreateAsync(CreateRecord(conversationId: "internal", type: ConversationType.Internal));
        await store.AppendMessagesAsync("t1", "internal", 1,
            new[] { CreateMessage("m2", 1, content: "internal needle") });

        Assert.Empty(await store.ListConversationsAsync("t1", 0, 10));
        Assert.Empty(await store.SearchConversationsAsync("t1", "needle", 0, 10));
    }

    [Fact]
    public async Task UpdateStatus_ExpectedVersion_Succeeds()
    {
        var store = new InMemoryConversationStore(UserContext());
        await store.CreateAsync(CreateRecord());

        var ok = await store.UpdateStatusAsync("t1", "c1", ConversationStatus.Completed, 1);

        Assert.True(ok);
        var record = await store.GetRecordAsync("t1", "c1");
        Assert.Equal(ConversationStatus.Completed, record!.Status);
        Assert.Equal(2, record.Version);
    }

    [Fact]
    public async Task UpdateStatus_WrongVersion_Fails()
    {
        var store = new InMemoryConversationStore(UserContext());
        await store.CreateAsync(CreateRecord());

        var ok = await store.UpdateStatusAsync("t1", "c1", ConversationStatus.Completed, 5);
        Assert.False(ok);
    }

    [Theory]
    [InlineData("u2", "t1", true)]
    [InlineData("U1", "t1", true)]
    [InlineData("u1", "t2", true)]
    [InlineData("u1", "T1", true)]
    [InlineData(null, "t1", true)]
    [InlineData("", "t1", true)]
    [InlineData(" ", "t1", true)]
    [InlineData("u1", null, true)]
    [InlineData("u1", "", true)]
    [InlineData("u1", " ", true)]
    [InlineData("u1", "t1", false)]
    public async Task AllOperations_UntrustedOrForeignIdentity_DenyWithoutMutating(
        string? userId, string? tenantId, bool isAuthenticated)
    {
        FakeUserContext identity = new("u1");
        InMemoryConversationStore store = new(identity);
        Assert.True(await store.CreateAsync(CreateRecord()));
        Assert.True((await store.AppendMessagesAsync("t1", "c1", 1,
            [CreateMessage("owner-message", 1, content: "private needle")])).Success);

        identity.UserId = userId!;
        identity.TenantId = tenantId;
        identity.IsAuthenticated = isAuthenticated;

        Assert.Null(await store.GetRecordAsync("t1", "c1"));
        Assert.Empty(await store.GetMessagesAsync("t1", "c1", 10));
        Assert.Empty(await store.GetMessagesPagedAsync("t1", "c1", 0, 10));
        Assert.Empty(await store.ListConversationsAsync("t1", 0, 10));
        Assert.Empty(await store.SearchConversationsAsync("t1", "needle", 0, 10));
        Assert.False(await store.CreateAsync(CreateRecord(conversationId: "forged")));
        AppendResult append = await store.AppendMessagesAsync("t1", "c1", 2,
            [CreateMessage("attacker-message", 2)]);
        AppendResult conflict = await store.AppendMessagesAsync("t1", "c1", 999, []);
        Assert.False(append.Success);
        Assert.False(conflict.Success);
        Assert.Equal("Conversation not found", append.ConflictReason);
        Assert.Equal(append.ConflictReason, conflict.ConflictReason);
        foreach (ConversationStatus status in Enum.GetValues<ConversationStatus>())
        {
            Assert.False(await store.UpdateStatusAsync("t1", "c1", status, 2));
        }
        Assert.False(await store.SoftDeleteAsync("t1", "c1"));
        Assert.False(await store.RecordCompressionAsync("t1", "c1", new ContextSummary
        {
            CompressionId = "unauthorized",
            Strategy = "test",
            Trigger = "Manual",
            Status = "Succeeded"
        }));

        identity.UserId = "u1";
        identity.TenantId = "t1";
        identity.IsAuthenticated = true;
        ConversationRecord record = Assert.IsType<ConversationRecord>(await store.GetRecordAsync("t1", "c1"));
        Assert.Equal(2, record.Version);
        Assert.Equal(ConversationStatus.Running, record.Status);
        Assert.Equal("owner-message", Assert.Single(record.Messages).MessageId);
        Assert.Empty(record.ContextSummaries);
        Assert.False(record.IsDeletedByUser);
        Assert.Null(await store.GetRecordAsync("t1", "forged"));
    }

    [Theory]
    [InlineData("u2", "t1")]
    [InlineData("u1", "t2")]
    [InlineData("U1", "t1")]
    [InlineData("u1", "T1")]
    [InlineData(null, "t1")]
    [InlineData("", "t1")]
    public async Task CreateAsync_ForgedRecordIdentity_ReturnsFalse(string? userId, string tenantId)
    {
        InMemoryConversationStore store = new(UserContext());

        Assert.False(await store.CreateAsync(CreateRecord(tenantId: tenantId, userId: userId!)));
        Assert.Null(await store.GetRecordAsync("t1", "c1"));
    }

    [Fact]
    public async Task GetAndMutate_DeletedConversation_DenyOwnerAccess()
    {
        InMemoryConversationStore store = new(UserContext());
        Assert.True(await store.CreateAsync(CreateRecord()));
        Assert.True(await store.RecordCompressionAsync("t1", "c1", new ContextSummary
        {
            CompressionId = "owned",
            Strategy = "test",
            Trigger = "Manual",
            Status = "Succeeded"
        }));
        Assert.True(await store.SoftDeleteAsync("t1", "c1"));

        Assert.Null(await store.GetRecordAsync("t1", "c1"));
        Assert.Empty(await store.GetMessagesAsync("t1", "c1", 10));
        Assert.Empty(await store.GetMessagesPagedAsync("t1", "c1", 0, 10));
        Assert.False((await store.AppendMessagesAsync("t1", "c1", 1, [])).Success);
        Assert.False(await store.UpdateStatusAsync("t1", "c1", ConversationStatus.Completed, 1));
    }

}
