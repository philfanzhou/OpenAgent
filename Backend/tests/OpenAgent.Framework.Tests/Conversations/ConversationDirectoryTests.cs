using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Security;
using OpenAgent.Framework.Entities;
using Xunit;

namespace OpenAgent.Framework.Tests.Conversations;

public sealed class ConversationDirectoryTests
{
    private sealed class Factory : IDbContextFactory<OpenAgentDbContext>
    {
        private readonly DbContextOptions<OpenAgentDbContext> options = new DbContextOptionsBuilder<OpenAgentDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        public OpenAgentDbContext CreateDbContext() => new(options);
    }

    private sealed class User : ICurrentUserContext
    {
        public string TenantId => "tenant";
        public string UserId => "owner";
        public bool IsAuthenticated => true;
        public IReadOnlyList<string> Roles => [];
        public bool IsInRole(string role) => false;
    }

    private readonly Factory factory = new();
    private EfConversationDirectory Directory => new(factory, new User(), NullLogger<EfConversationDirectory>.Instance);

    private static ConversationEntity Row(string id, string owner = "owner") => new()
    {
        TenantId = "tenant", ConversationId = id, UserId = owner, Title = "auto",
        Status = (int)ConversationStatus.Completed, LastMessageAt = DateTimeOffset.UnixEpoch
    };

    [Fact]
    public async Task Directory_EditsStaleRowsWithoutChangingExecutionAndHidesWrongPartitions()
    {
        await using var db = factory.CreateDbContext();
        var stale = Row("old");
        stale.Status = (int)ConversationStatus.Running;
        stale.UpdatedAt = DateTimeOffset.UtcNow.AddHours(-27);
        var foreign = Row("foreign");
        db.Conversations.AddRange(stale, foreign);
        db.Entry(foreign).Property(item => item.PartitionId).CurrentValue = "different";
        await db.SaveChangesAsync();
        await Directory.ChangeAsync("tenant", "old", new(["old"], Favorite: true), default);
        await Directory.ChangeAsync("tenant", "old", new(["old"], Pinned: true), default);
        var page = await Directory.PageAsync("tenant", null, false, false, null, 10, default);
        var result = Assert.Single(page.Items);
        Assert.True(result.Favorite);
        Assert.True(result.Pinned);
        Assert.Equal(ConversationStatus.Running, result.Status);
        Assert.Equal(stale.UpdatedAt, result.UpdatedAt);
    }

    [Fact]
    public async Task Directory_PagesTiesAndFindsOldMessagesWithoutDuplicates()
    {
        await using var db = factory.CreateDbContext();
        for (int i = 0; i < 1005; i++)
            db.Conversations.Add(Row($"c{i:D4}"));
        db.Conversations.Add(Row("other", "stranger"));
        for (int i = 0; i < 2; i++)
            db.ConversationMessages.Add(new ConversationMessageEntity
            {
                ConversationId = "c1004", MessageId = $"m{i}", Role = "user", Sequence = i, Content = "100% Needle"
            });
        await db.SaveChangesAsync();
        var directory = Directory;
        await directory.ChangeAsync("tenant", "c1003", new(["c1003"], Pinned: true), default);
        ConversationCursor? cursor = null;
        List<string> ids = [];
        do
        {
            var page = await directory.PageAsync("tenant", null, false, false, cursor, 101, default);
            Assert.InRange(page.Items.Count, 1, 100);
            ids.AddRange(page.Items.Select(r => r.ConversationId));
            cursor = page.Next;
        } while (cursor != null);
        Assert.Equal(1005, ids.Count);
        Assert.Equal(1005, ids.Distinct().Count());
        Assert.Equal("c1003", ids.First());
        foreach (string term in new[] { "C1004", "% neeDle" })
            Assert.Equal("c1004", Assert.Single((await directory.PageAsync(
                "tenant", term, false, false, null, 20, default)).Items).ConversationId);
    }

    [Fact]
    public async Task Directory_ProtectsManualTitleAndRefusesOtherOwnersAndActiveRuns()
    {
        await using var db = factory.CreateDbContext();
        var running = Row("running");
        running.Status = (int)ConversationStatus.Running;
        db.Conversations.AddRange(Row("a"), Row("b", "other"), running);
        await db.SaveChangesAsync();

        var change = new ConversationChange(["a"], "Mine", Favorite: true, Archived: true);
        Assert.Null((await Directory.ChangeAsync("tenant", "a", change, default)).Error);
        await db.Entry(db.Conversations.Local.Single(c => c.ConversationId == "a")).ReloadAsync();
        db.Conversations.Local.Single(c => c.ConversationId == "a").Title = "Late summary";
        await db.SaveChangesAsync();
        var page = await Directory.PageAsync("tenant", "mine", true, true, null, 5, default);
        Assert.Equal("Mine", Assert.Single(page.Items).Title);
        var delete = new ConversationChange(["a", "b", "running"], Delete: true);
        Assert.Equal("not_found", (await Directory.ChangeAsync("other", "a", delete, default)).Error);
        Assert.Equal("not_found", (await Directory.ChangeAsync("tenant", "b", delete, default)).Error);
        Assert.Equal("running", (await Directory.ChangeAsync("tenant", "running", delete, default)).Error);
        Assert.Null((await Directory.ChangeAsync("tenant", "a", delete, default)).Error);
        Assert.Empty((await Directory.PageAsync("tenant", null, true, false, null, 5, default)).Items);
    }
}
