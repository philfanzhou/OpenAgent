using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using OpenAgent.Contracts.Approvals;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Security;
using OpenAgent.Framework.Entities;
using Xunit;

namespace OpenAgent.Framework.Tests.Conversations;

public sealed class ConversationBranchTests
{
    private sealed class Factory : SaveChangesInterceptor, IDbContextFactory<OpenAgentDbContext>
    {
        private readonly string name = Guid.NewGuid().ToString();
        public bool RejectWrites { get; set; }
        public OpenAgentDbContext CreateDbContext() => new(new DbContextOptionsBuilder<OpenAgentDbContext>()
            .UseInMemoryDatabase(name).AddInterceptors(this).Options);
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            => RejectWrites ? throw new DbUpdateException("test failure") : ValueTask.FromResult(result);
    }

    private sealed class User(string userId = "owner") : ICurrentUserContext
    {
        public string TenantId => "tenant";
        public string UserId => userId;
        public bool IsAuthenticated => true;
        public IReadOnlyList<string> Roles => [];
        public bool IsInRole(string role) => false;
    }

    private sealed class Receipts(string state = "completed", string? step = null) : IConversationTurnJournal
    {
        public IConversationTurnWriter Begin(OpenAgent.Contracts.Runtime.TurnContext turn, string input)
            => throw new InvalidOperationException("Branch creation must not begin execution");
        public IReadOnlyList<ConversationTurn> Read(string tenantId, string userId, string conversationId) =>
            [new("turn", "trace", "input", DateTimeOffset.UtcNow, state,
                step == null ? [new("id", "tool", "pending", null)] : [])
            {
                Steps = step == null ? [] : [new("tool", "id", 1, step)]
            }];
    }

    private readonly Factory factory = new();

    private EfCoreConversationStore Store(User user) =>
        new(factory, user, NullLogger<EfCoreConversationStore>.Instance);

    [Theory]
    [InlineData("completed", "unknown", "regenerate")]
    [InlineData("completed", "waiting", "edit")]
    [InlineData("completed", "running", "branch")]
    [InlineData("queued", "completed", "branch")]
    [InlineData("waiting_approval", "completed", "regenerate")]
    public async Task RejectsUnsettledTurnsWithoutPendingOperations(string state, string step, string operation)
    {
        await Seed();
        var result = await Branches(receipts: new Receipts(state, step)).CreateAsync("tenant", "source",
            new(operation == "edit" ? "m4" : "m5", operation, Guid.NewGuid()));
        Assert.Equal("unconfirmed", result.Error);
    }

    private EfConversationBranchStore Branches(string owner = "owner", IConversationTurnJournal? receipts = null)
        => new(factory, Store(new(owner)), new User(owner), receipts);

    private async Task Seed(ConversationStatus status = ConversationStatus.Completed)
    {
        await using var db = factory.CreateDbContext();
        db.Conversations.Add(new ConversationEntity
        {
            ConversationId = "source", TenantId = "tenant", UserId = "owner", Status = (int)status,
            MessageCount = 6, Version = 1
        });
        string[] roles = ["user", "assistant", "tool", "assistant", "user", "assistant"];
        for (int i = 0; i < roles.Length; ++i)
            db.ConversationMessages.Add(new ConversationMessageEntity
            {
                ConversationId = "source", MessageId = $"m{i}", Sequence = i + 1, Role = roles[i],
                Content = $"text{i}", ToolCallId = i is 1 or 2 ? "call" : null, TraceId = "trace"
            });
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData("branch", "m5", "text0,text3,text4,text5")]
    [InlineData("branch", "m4", "text0,text3,text4")]
    [InlineData("edit", "m4", "text0,text3")]
    [InlineData("edit", "m0", "")]
    [InlineData("regenerate", "m5", "text0,text3")]
    public async Task CreatesOneBranchWithSafeHistoryAndOrigin(string operation, string messageId, string expected)
    {
        await Seed();
        var request = new BranchRequest(messageId, operation, Guid.NewGuid());
        var created = await Branches().CreateAsync("tenant", "source", request);
        Assert.True(created.Created);
        var replay = await Branches().CreateAsync("tenant", "source", request);
        Assert.False(replay.Created);
        Assert.Equal(created.FileIds, replay.FileIds);
        Assert.Equal(created.ConversationId, replay.ConversationId);

        var copy = await Store(new()).GetRecordAsync("tenant", created.ConversationId!);
        Assert.Equal(new BranchSource("source", messageId, operation), copy!.BranchSource);
        Assert.Equal(expected, string.Join(',', copy.Messages.Select(m => m.Content)));
        Assert.All(copy.Messages, m => { Assert.Null(m.ToolCallId); Assert.Null(m.TraceId); });
        Assert.Equal(6, (await Store(new()).GetRecordAsync("tenant", "source"))!.Messages.Count);
    }

    [Fact]
    public async Task CreateAsync_LongManualTitle_DoesNotSplitSurrogatePair()
    {
        await Seed();
        await using var db = factory.CreateDbContext();
        string prefix = new('a', 499);
        (await db.Conversations.SingleAsync()).ManualTitle = prefix + "😀";
        await db.SaveChangesAsync();

        var result = await Branches().CreateAsync("tenant", "source", new("m5", "branch", Guid.NewGuid()));
        var branch = await Store(new()).GetRecordAsync("tenant", result.ConversationId!);
        Assert.Equal("分支 · " + prefix, branch!.Title);
    }

    [Theory]
    [InlineData(ToolApprovalState.Pending, ToolApprovalExecutionState.NotExecuted, true)]
    [InlineData(ToolApprovalState.Approved, ToolApprovalExecutionState.NotExecuted, false)]
    [InlineData(ToolApprovalState.Approved, ToolApprovalExecutionState.Executed, true)]
    public async Task ExpirationOnlySettlesPendingApprovals(ToolApprovalState state, ToolApprovalExecutionState execution, bool allowed)
    {
        await Seed();
        await using var db = factory.CreateDbContext();
        db.ToolApprovals.Add(new ToolApprovalEntity
        {
            ApprovalId = "old", TenantId = "tenant", UserId = "owner", ConversationId = "source",
            TurnId = "turn", ToolName = "example", CallId = "test", State = (int)state, Execution = (int)execution,
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-2), ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1)
        });
        await db.SaveChangesAsync();
        var result = await Branches().CreateAsync("tenant", "source", new("m5", "regenerate", Guid.NewGuid()));
        Assert.Equal(allowed, result.Created);
        if (!allowed) Assert.Equal("unconfirmed", result.Error);
    }

    [Fact]
    public async Task BranchReload_RetainsModelChoiceWithoutExecutionMetadata()
    {
        await Seed();
        await using var db = factory.CreateDbContext();
        var answer = await db.ConversationMessages.SingleAsync(m => m.MessageId == "m5");
        db.Entry(answer).Property(m => m.MetadataJson).CurrentValue = """{"llmProfileId":"work","reasoning":"private","extensions":{"turnId":"parent"}}""";
        await db.SaveChangesAsync();

        var result = await Branches().CreateAsync("tenant", "source", new("m5", "branch", Guid.NewGuid()));
        var branch = await Store(new()).GetRecordAsync("tenant", result.ConversationId!);
        var metadata = branch!.Messages.Last().Metadata;
        Assert.Equal("work", metadata?.LlmProfileId);
        Assert.Null(metadata!.Reasoning);
        Assert.False(metadata.Extensions?.ContainsKey("turnId") == true);
        Assert.DoesNotContain("parent", System.Text.Json.JsonSerializer.Serialize(metadata));
    }

    [Fact]
    public async Task RejectsForeignOwnersToolAnchorsPendingReceiptsAndMissingFiles()
    {
        await Seed();
        var request = new BranchRequest("m5", "regenerate", Guid.NewGuid());
        Assert.Equal("not_found", (await Branches("other").CreateAsync("tenant", "source", request)).Error);
        Assert.Equal("not_found", (await Branches().CreateAsync("other", "source", request)).Error);
        Assert.Equal("invalid_anchor", (await Branches().CreateAsync("tenant", "source", request with { MessageId = "m1" })).Error);
        Assert.Equal("unconfirmed", (await Branches(receipts: new Receipts()).CreateAsync("tenant", "source", request)).Error);

        await using var db = factory.CreateDbContext();
        db.MessageFileReferences.Add(new MessageFileReferenceEntity { MessageId = "m4", FileId = "missing" });
        await db.SaveChangesAsync();
        Assert.Equal("file_unavailable", (await Branches().CreateAsync("tenant", "source", request)).Error);
        Assert.Single(db.Conversations);
    }

    [Theory]
    [InlineData("branch", "m5")]
    [InlineData("edit", "m4")]
    [InlineData("regenerate", "m5")]
    public async Task VerifiedFilesAreLinkedAndReplayedWithoutCopyingStorage(string operation, string messageId)
    {
        await Seed();
        await using var db = factory.CreateDbContext();
        db.FileAssets.Add(new FileAssetEntity
        {
            FileId = "attached", TenantId = "tenant", OwnerUserId = "owner", FileName = "data.csv",
            Sha256 = "test", MediaType = "text/csv", ObjectKey = "data-key",
            State = (int)OpenAgent.Contracts.Files.FileAssetState.Ready
        });
        db.ConversationFileReferences.Add(new ConversationFileReferenceEntity
            { ConversationId = "source", FileId = "attached" });
        db.MessageFileReferences.Add(new MessageFileReferenceEntity { MessageId = "m4", FileId = "attached" });
        await db.SaveChangesAsync();
        var request = new BranchRequest(messageId, operation, Guid.NewGuid());
        var result = await Branches().CreateAsync("tenant", "source", request);
        Assert.True(result.Created);
        var replay = await Branches().CreateAsync("tenant", "source", request);
        Assert.False(replay.Created);
        Assert.Equal(result.ConversationId, replay.ConversationId);
        Assert.Equal(result.FileIds, replay.FileIds);
        Assert.Equal(2, await db.ConversationFileReferences.CountAsync());
        Assert.Equal(operation == "branch" ? 2 : 1, await db.MessageFileReferences.CountAsync());
        Assert.Single(db.FileAssets);
        var copy = await Store(new()).GetRecordAsync("tenant", result.ConversationId!);
        if (operation == "branch")
            Assert.Equal("attached", Assert.Single(copy!.Messages[2].FileIds));
        else
            Assert.Equal("attached", Assert.Single(replay.FileIds!));
    }

    [Fact]
    public async Task RetryingDeletedBranchReportsConflict()
    {
        await Seed();
        var request = new BranchRequest("m5", "branch", Guid.NewGuid());
        var branch = await Branches().CreateAsync("tenant", "source", request);
        await using var db = factory.CreateDbContext();
        var row = await db.Conversations.SingleAsync(c => c.ConversationId == branch.ConversationId);
        row.IsDeletedByUser = true;
        await db.SaveChangesAsync();
        Assert.Equal("request_conflict", (await Branches().CreateAsync("tenant", "source", request)).Error);
    }

    [Theory]
    [InlineData(ConversationStatus.Completed)]
    [InlineData(ConversationStatus.Failed)]
    [InlineData(ConversationStatus.Cancelled)]
    public async Task SettledAnchorSurvivesStoppedTurnButNotUnknownEffects(ConversationStatus status)
    {
        await Seed(status);
        var branch = Branches(receipts: new Receipts("interrupted", "completed"));
        var request = new BranchRequest("m4", "edit", Guid.NewGuid());
        Assert.True((await branch.CreateAsync("tenant", "source", request)).Created);
        var uncertain = Branches(receipts: new Receipts("interrupted", "unknown"));
        Assert.Equal("unconfirmed", (await uncertain.CreateAsync("tenant", "source",
            new("m4", "edit", Guid.NewGuid()))).Error);
    }

    [Fact]
    public async Task RunningConversationCannotBranch()
    {
        await Seed(ConversationStatus.Running);
        Assert.Equal("unconfirmed", (await Branches().CreateAsync("tenant", "source",
            new("m5", "branch", Guid.NewGuid()))).Error);
    }

    [Fact]
    public async Task WriteFailureDoesNotPublishPartialHistoryAndCanRetryWithSameKey()
    {
        await Seed();
        var request = new BranchRequest("m5", "branch", Guid.NewGuid());
        factory.RejectWrites = true;
        Assert.Equal("write_failed", (await Branches().CreateAsync("tenant", "source", request)).Error);
        await using var db = factory.CreateDbContext();
        Assert.Single(db.Conversations);
        Assert.Equal(6, await db.ConversationMessages.CountAsync());
        factory.RejectWrites = false;
        Assert.True((await Branches().CreateAsync("tenant", "source", request)).Created);
    }
}
