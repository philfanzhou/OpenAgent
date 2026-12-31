using Microsoft.EntityFrameworkCore;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Framework.Conversations;
using Xunit;

namespace OpenAgent.Framework.Tests;

public sealed class ChatTaskStoreTests
{
    private const string Variable = "OPENAGENT_TEST_TASK_DATABASE";
    private sealed class TaskDatabaseFactAttribute : FactAttribute
    {
        public TaskDatabaseFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
                Skip = $"Set {Variable} to a migrated PostgreSQL test database.";
        }
    }

    private sealed class Contexts : IDbContextFactory<OpenAgentDbContext>
    {
        public OpenAgentDbContext CreateDbContext() => new(new DbContextOptionsBuilder<OpenAgentDbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable(Variable)).Options);
    }

    [TaskDatabaseFact]
    public async Task AccountMemory_ConcurrentFirstWritesAreAtomicAndSharedOnlyWithinOwner()
    {
        var first = new EfAccountMemory(new Contexts());
        var second = new EfAccountMemory(new Contexts());
        string tenant = Guid.NewGuid().ToString("N");
        const string user = "user:one";
        try
        {
            await Task.WhenAll(first.WriteAsync(tenant, user, "one", default),
                second.WriteAsync(tenant, user, "two", default));
            Assert.Contains(await second.ReadAsync(tenant, user, default), new[] { "one", "two" });
            await first.WriteAsync(tenant, user, "it's updated", default);
            Assert.Equal("it's updated", await second.ReadAsync(tenant, user, default));
            Assert.Null(await second.ReadAsync(tenant, "other", default));
            Assert.Null(await second.ReadAsync(tenant + ":user", "one", default));
            await second.WriteAsync(tenant, user, null, default);
            Assert.Null(await first.ReadAsync(tenant, user, default));
        }
        finally
        {
            await first.WriteAsync(tenant, user, null, default);
        }
    }

    [TaskDatabaseFact]
    public async Task TaskHistory_IsolatesOwner_PreservesFinalStatus_AndInterruptsOnRestart()
    {
        var contexts = new Contexts();
        var writer = new EfChatTaskStore(contexts);
        var reader = new EfChatTaskStore(new Contexts());
        string tenant = Guid.NewGuid().ToString("N");
        var a = new ChatTaskKey(tenant, "u", "c-" + tenant, Guid.NewGuid().ToString("N"));
        var b = a with { TurnId = Guid.NewGuid().ToString("N") };
        var now = DateTimeOffset.UtcNow;
        await using var db = contexts.CreateDbContext();
        try
        {
            await writer.StartAsync(new(a, now, "a", "demo", "same"), "running", default);
            await writer.StartAsync(new(b, now.AddHours(-26).AddMinutes(-1), "b", "demo", "same"), "queued", default);
            await writer.UpdateAsync(a, "waiting_approval", "approve-a", false, default);
            var page = await reader.ListAsync(tenant, "u", null, null, null, 1, _ => true, default);
            Assert.Equal(1, page.PendingCount);
            Assert.Equal(b.TurnId, Assert.Single(page.Items).TurnId);
            var next = await reader.ListAsync(tenant, "u", null, null, page.NextCursor, 1, _ => true, default);
            Assert.Equal(a.TurnId, Assert.Single(next.Items).TurnId);
            Assert.Empty((await reader.ListAsync(tenant, "other", null, null, null, 25, _ => true, default)).Items);
            Assert.Empty((await reader.ListAsync("other", "u", null, null, null, 25, _ => true, default)).Items);
            // Terminal write failed for a, but b in the same conversation is still live.
            bool Active(ChatTaskKey key) => key == b;
            var waiting = await reader.ListAsync(tenant, "u", "waiting_approval", null, null, 1, Active, default);
            Assert.Empty(waiting.Items);
            Assert.Equal(0, waiting.PendingCount);
            var stale = await reader.ListAsync(tenant, "u", "interrupted", null, null, 1, Active, default);
            var orphan = Assert.Single(stale.Items);
            Assert.Equal(a.TurnId, orphan.TurnId);
            Assert.Equal("interrupted", orphan.State);
            Assert.False(orphan.CanStop);
            Assert.Null(orphan.ApprovalId);
            Assert.Null(stale.NextCursor);
            var queued = await reader.ListAsync(tenant, "u", "queued", null, null, 1, Active, default);
            Assert.True(Assert.Single(queued.Items).CanStop);
            Assert.Equal("not_found", await reader.GetStopStatusAsync(a with { UserId = "other" }, default));
            Assert.Equal("not_found", await reader.GetStopStatusAsync(a with { ConversationId = "other" }, default));
            Assert.Equal("running", await reader.GetStopStatusAsync(a, default));
            await writer.UpdateAsync(a, "completed", null, true, default);
            await writer.UpdateAsync(a, "running", null, false, default);
            Assert.Equal("finished", await reader.GetStopStatusAsync(a, default));
            Assert.False(Assert.Single((await reader.ListAsync(tenant, "u", "completed", a.ConversationId, null, 5, _ => true, default)).Items).CanStop);
            var recent = b with { TurnId = Guid.NewGuid().ToString("N") };
            await writer.StartAsync(new(recent, now.AddHours(-26).AddMinutes(1), "recent", "demo", "same"), "running", default);
            await reader.InterruptUnfinishedAsync(default);
            Assert.Equal("running", await reader.GetStopStatusAsync(recent, default));
            await writer.UpdateAsync(recent, "completed", null, true, default);
            await reader.InterruptUnfinishedAsync(default);
            Assert.Equal("completed", (await db.ChatTasks.SingleAsync(row => row.TurnId == recent.TurnId)).State);
            Assert.Equal("finished", await reader.GetStopStatusAsync(b, default));
            var interrupted = Assert.Single((await reader.ListAsync(tenant, "u", "interrupted", null, null, 5, _ => true, default)).Items);
            Assert.Equal(b.TurnId, interrupted.TurnId);
            Assert.False(interrupted.CanStop);
            Assert.Null(interrupted.ApprovalId);
            Assert.Equal(0, (await reader.ListAsync(tenant, "u", "waiting_approval", null, null, 5, _ => true, default)).PendingCount);

        }
        finally
        {
            await db.ChatTasks.Where(row => row.TenantId == tenant).ExecuteDeleteAsync();
        }
    }
}
