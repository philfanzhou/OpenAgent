using Microsoft.EntityFrameworkCore;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Framework.Conversations;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using Xunit;

namespace OpenAgent.Framework.Tests;

public sealed class ChatTaskStoreTests
{
    private const string Variable = "OPENAGENT_TEST_TASK_DATABASE";
    private sealed class TaskDatabaseFactAttribute : FactAttribute
    {
        public TaskDatabaseFactAttribute(bool needsRedis = false)
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
                Skip = $"Set {Variable} to a migrated PostgreSQL test database.";
            else if (needsRedis && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENAGENT_TEST_TASK_REDIS")))
                Skip = "Set OPENAGENT_TEST_TASK_REDIS to a test Redis instance.";
        }
    }

    private sealed class Contexts : IDbContextFactory<OpenAgentDbContext>
    {
        public OpenAgentDbContext CreateDbContext() => new(new DbContextOptionsBuilder<OpenAgentDbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable(Variable)).Options);
    }

    [TaskDatabaseFact(true)]
    public async Task RemoteSignal_TracksExactTurnAndRequestsStop()
    {
        string redis = Environment.GetEnvironmentVariable("OPENAGENT_TEST_TASK_REDIS")!;
        using var connection = await ConnectionMultiplexer.ConnectAsync(redis);
        var signals = new RedisChatTaskSignals(connection, NullLogger<RedisChatTaskSignals>.Instance);
        var contexts = new Contexts();
        var remote = new EfChatTaskStore(contexts, signals);
        var key = new ChatTaskKey(Guid.NewGuid().ToString("N"), "u", "c", Guid.NewGuid().ToString("N"));
        using var timeout = new CancellationTokenSource();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var db = contexts.CreateDbContext();
        Assert.False(await signals.RequestStopAsync(key, default));
        var watch = signals.WatchAsync(key, () => stopped.SetResult(), timeout.Token);
        try
        {
            await remote.StartAsync(new(key, DateTimeOffset.UtcNow, "test", "agent", null), "running", default);
            var page = await remote.ListAsync(key.TenantId, "u", null, null, null, 10, _ => false, default);
            Assert.Equal("running", Assert.Single(page.Items).State);
            Assert.Equal("not_found", await remote.GetStopStatusAsync(key with { UserId = "other" }, default));
            Assert.True(await signals.RequestStopAsync(key, default));
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(12));
            Assert.True(await signals.ReadStopAsync(key, default));
            await remote.UpdateAsync(key, "cancelled", null, true, default);
            var ended = await remote.ListAsync(key.TenantId, "u", null, null, null, 10, _ => false, default);
            Assert.Equal("cancelled", Assert.Single(ended.Items).State);
        }
        finally
        {
            timeout.Cancel();
            await watch;
            await db.ChatTasks.Where(row => row.TenantId == key.TenantId).ExecuteDeleteAsync();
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
