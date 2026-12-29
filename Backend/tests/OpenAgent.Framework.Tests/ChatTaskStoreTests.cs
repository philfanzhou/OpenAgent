using Microsoft.EntityFrameworkCore;
using Moq;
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

    [TaskDatabaseFact]
    public async Task ListAsync_FiltersBeforeRedisAndKeepsGlobalApprovalCount()
    {
        var contexts = new Contexts();
        var signals = new Mock<IChatTaskSignals>(MockBehavior.Strict);
        var store = new EfChatTaskStore(contexts, signals.Object);
        string tenant = Guid.NewGuid().ToString("N");
        ChatTaskKey Key(string name) => new(tenant, "u", name, Guid.NewGuid().ToString("N"));
        var past = Key("past");
        var remote = Key("remote");
        var local = Key("local");
        var approval = Key("approval");
        Task<ChatTaskPage> List(string? conversation) =>
            store.ListAsync(tenant, "u", null, conversation, null, 1, key => key == local, default);
        await using var db = contexts.CreateDbContext();
        try
        {
            foreach (var key in new[] { past, remote, local })
                await store.StartAsync(new(key, DateTimeOffset.UtcNow, "test", null, null), "running", default);
            await store.UpdateAsync(past, "completed", null, true, default);
            Assert.Equal("completed", Assert.Single((await List("past")).Items).State);
            signals.VerifyNoOtherCalls();
            signals.SetupSequence(s => s.ReadAsync(It.Is<IReadOnlyList<ChatTaskKey>>(keys => keys.Count == 1 && keys[0] == local), default))
                .ReturnsAsync([ChatTaskSignal.Unavailable])
                .ReturnsAsync([ChatTaskSignal.Missing])
                .ReturnsAsync([ChatTaskSignal.Stopping]);
            Assert.True(Assert.Single((await List("local")).Items).CanStop);
            Assert.True(Assert.Single((await List("local")).Items).CanStop);
            var stopping = Assert.Single((await List("local")).Items);
            Assert.True(stopping.StopRequested);
            Assert.False(stopping.CanStop);

            signals.Setup(s => s.ReadAsync(It.Is<IReadOnlyList<ChatTaskKey>>(keys => keys.Count == 1 && keys[0] == remote), default))
                .ReturnsAsync([ChatTaskSignal.Unavailable]);
            var item = Assert.Single((await List("remote")).Items);
            Assert.Equal("running", item.State);
            Assert.False(item.CanStop);

            await store.StartAsync(new(approval, DateTimeOffset.UtcNow, "test", null, null), "waiting_approval", default);
            signals.Setup(s => s.ReadAsync(It.Is<IReadOnlyList<ChatTaskKey>>(keys => keys.Count == 1 && keys[0] == approval), default))
                .ReturnsAsync([ChatTaskSignal.Live]);
            Assert.Equal(1, (await List("past")).PendingCount);
            signals.Setup(s => s.ReadAsync(It.Is<IReadOnlyList<ChatTaskKey>>(keys =>
                    keys.Count == 2 && keys.Contains(approval) && keys.Contains(local)), default))
                .ReturnsAsync([ChatTaskSignal.Live, ChatTaskSignal.Live]);
            var first = await List(null);
            Assert.Equal(1, first.PendingCount);
            Assert.NotNull(first.NextCursor);
        }
        finally
        {
            await db.ChatTasks.Where(row => row.TenantId == tenant).ExecuteDeleteAsync();
        }
    }

    [TaskDatabaseFact(true)]
    public async Task RemoteStop_SurvivesPresenceExpiryWithoutRevivingAnOfflineTurn()
    {
        using var connection = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable("OPENAGENT_TEST_TASK_REDIS")!);
        var signals = new RedisChatTaskSignals(connection, NullLogger<RedisChatTaskSignals>.Instance);
        var key = new ChatTaskKey(Guid.NewGuid().ToString("N"), "u", "c", Guid.NewGuid().ToString("N"));
        var db = connection.GetDatabase();
        var presence = RedisChatTaskSignals.Signal(key);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await db.StringSetAsync(presence, "live", TimeSpan.FromSeconds(30));
            Assert.Equal(ChatTaskSignal.Stopping, await signals.RequestStopAsync(key, default));
            Assert.True(await db.KeyTimeToLiveAsync(presence) <= TimeSpan.FromSeconds(30));
            // Simulate the presence TTL elapsing while the worker cannot reach Redis.
            await db.KeyDeleteAsync(presence);
            Assert.Equal(ChatTaskSignal.Missing, Assert.Single(await signals.ReadAsync([key], default)));
            Assert.Equal(ChatTaskSignal.Missing, await signals.RequestStopAsync(key, default));
            Assert.Equal(ChatTaskSignal.Missing, await signals.RequestStopAsync(key with { TurnId = "other" }, default));

            bool cancelled = false;
            await signals.WatchAsync(key, () => { cancelled = true; timeout.Cancel(); }, default, timeout.Token);
            Assert.True(cancelled);
            Assert.Equal(ChatTaskSignal.Stopping, Assert.Single(await signals.ReadAsync([key], default)));
        }
        finally
        {
            await db.KeyDeleteAsync([presence, presence.Append(":stop")]);
        }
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
        Assert.Equal(ChatTaskSignal.Missing, await signals.RequestStopAsync(key, default));
        using var execution = new CancellationTokenSource();
        var watch = signals.WatchAsync(key, () => { execution.Cancel(); stopped.SetResult(); }, execution.Token, timeout.Token);
        try
        {
            await remote.StartAsync(new(key, DateTimeOffset.UtcNow, "test", "agent", null), "running", default);
            var page = await remote.ListAsync(key.TenantId, "u", null, null, null, 10, _ => false, default);
            Assert.Equal("running", Assert.Single(page.Items).State);
            Assert.Equal("not_found", await remote.GetStopStatusAsync(key with { UserId = "other" }, default));
            Assert.Equal(ChatTaskSignal.Stopping, await signals.RequestStopAsync(key, default));
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(12));
            Assert.Equal(ChatTaskSignal.Stopping, Assert.Single(await signals.ReadAsync([key], default)));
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
