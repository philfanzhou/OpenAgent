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
    public async Task SharedIndex_IsolatesOwner_AndAcceptsOnlyMatchingLiveStops()
    {
        var contexts = new Contexts();
        var writer = new EfChatTaskStore(contexts);
        var reader = new EfChatTaskStore(new Contexts());
        string tenant = Guid.NewGuid().ToString("N");
        var a = new ChatTaskKey(tenant, "u", "c-" + tenant, Guid.NewGuid().ToString("N"), Guid.NewGuid());
        var b = a with { TurnId = Guid.NewGuid().ToString("N") };
        var now = DateTimeOffset.UtcNow;
        await using var db = contexts.CreateDbContext();
        try
        {
            await writer.StartAsync(new(a, now, "a", "demo", "same"), "running", default);
            await writer.StartAsync(new(b, now, "b", "demo", "same"), "queued", default);
            await writer.UpdateAsync(a, "waiting_approval", "approve-a", false, default);
            var page = await reader.ListAsync(tenant, "u", null, null, null, 1, default);
            Assert.Equal(1, page.PendingCount);
            Assert.Equal(b.TurnId, Assert.Single(page.Items).TurnId);
            var next = await reader.ListAsync(tenant, "u", null, null, page.NextCursor, 1, default);
            Assert.Equal(a.TurnId, Assert.Single(next.Items).TurnId);
            Assert.Empty((await reader.ListAsync(tenant, "other", null, null, null, 25, default)).Items);
            Assert.Empty((await reader.ListAsync("other", "u", null, null, null, 25, default)).Items);
            Assert.Equal("not_found", await reader.RequestStopAsync(a with { UserId = "other" }, default));
            Assert.Equal("not_found", await reader.RequestStopAsync(a with { InstanceId = Guid.NewGuid() }, default));
            Assert.Equal("not_found", await reader.RequestStopAsync(a with { ConversationId = "other" }, default));
            Assert.Equal("requested", await reader.RequestStopAsync(a, default));
            Assert.Equal("requested", await reader.RequestStopAsync(a, default));
            Assert.Empty(await writer.HeartbeatAsync(Guid.NewGuid(), [a.TurnId], default));
            Assert.Equal(a, Assert.Single(await writer.HeartbeatAsync(a.InstanceId, [a.TurnId, b.TurnId], default)));
            await writer.UpdateAsync(a, "completed", null, true, default);
            await writer.UpdateAsync(a, "running", null, false, default);
            Assert.Equal("finished", await reader.RequestStopAsync(a, default));
            Assert.False(Assert.Single((await reader.ListAsync(tenant, "u", "completed", a.ConversationId, null, 5, default)).Items).CanStop);
            await db.ChatTasks.Where(row => row.TurnId == b.TurnId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.LeaseUntil, now.AddMinutes(-1)));
            Assert.Equal("instance_unavailable", await reader.RequestStopAsync(b, default));
            Assert.Equal(b.TurnId, Assert.Single((await reader.ListAsync(tenant, "u", "interrupted", null, null, 5, default)).Items).TurnId);
        }
        finally
        {
            await db.ChatTasks.Where(row => row.TenantId == tenant).ExecuteDeleteAsync();
        }
    }
}
