using Microsoft.EntityFrameworkCore;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Framework.Entities;

namespace OpenAgent.Framework.Conversations;

internal sealed class EfChatTaskStore(IDbContextFactory<OpenAgentDbContext> contexts, IChatTaskSignals? signals = null) : IChatTaskStore
{
    public async Task StartAsync(ChatTaskStart task, string state, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var key = task.Key;
        db.ChatTasks.Add(new()
        {
            TenantId = key.TenantId, UserId = key.UserId, ConversationId = key.ConversationId,
            TurnId = key.TurnId, TraceId = task.TraceId, Title = task.Title,
            AgentId = task.AgentId, StartedAt = task.StartedAt, State = state
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private static IQueryable<ChatTaskEntity> Exact(IQueryable<ChatTaskEntity> rows, ChatTaskKey key) =>
        rows.Where(row => row.TenantId == key.TenantId && row.UserId == key.UserId &&
            row.ConversationId == key.ConversationId && row.TurnId == key.TurnId);

    private static IQueryable<ChatTaskEntity> Owned(OpenAgentDbContext db, string tenant, string user) =>
        db.ChatTasks.AsNoTracking().Where(row => row.TenantId == tenant && row.UserId == user &&
            !db.Conversations.Any(c => c.ConversationId == row.ConversationId &&
                (c.IsDeletedByUser || c.Type != (int)ConversationType.User || c.TenantId != tenant || c.UserId != user)));

    public async Task UpdateAsync(ChatTaskKey key, string state, string? approvalId, bool terminal, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        DateTimeOffset? end = terminal ? now : null;
        await Exact(db.ChatTasks, key).Where(row => row.EndedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, state)
                .SetProperty(row => row.ApprovalId, approvalId).SetProperty(row => row.EndedAt, end), ct).ConfigureAwait(false);
    }

    public async Task<ChatTaskPage> ListAsync(string tenant, string user, string? state, string? conversation,
        long? before, int take, Func<ChatTaskKey, bool> isActive, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var owned = Owned(db, tenant, user);
        // Only inspect unfinished rows. A turn starting after this read must not be
        // mistaken for an orphan. A subsequently persisted terminal state always wins.
        var unfinished = await owned.Where(row => row.EndedAt == null)
            .Select(row => new ChatTaskKey(tenant, user, row.ConversationId, row.TurnId))
            .ToListAsync(ct).ConfigureAwait(false);
        var remote = unfinished.Where(key => !isActive(key)).ToArray();
        var states = signals == null ? new bool?[remote.Length] :
            await Task.WhenAll(remote.Select(key => signals.ReadStopAsync(key, ct))).ConfigureAwait(false);
        var missing = remote.Where((_, i) => states[i] == null).Select(key => key.TurnId).ToArray();
        var stopping = remote.Where((_, i) => states[i] == true).Select(key => key.TurnId).ToHashSet();
        var tasks = owned.Select(row => new
        {
            Row = row,
            State = row.EndedAt == null && missing.Contains(row.TurnId) ? "interrupted" : row.State
        });
        int pending = await tasks.CountAsync(task => task.State == "waiting_approval" && task.Row.EndedAt == null, ct)
            .ConfigureAwait(false);
        if (conversation != null) tasks = tasks.Where(task => task.Row.ConversationId == conversation);
        if (before != null) tasks = tasks.Where(task => task.Row.Cursor < before);
        if (state != null) tasks = tasks.Where(task => task.State == state);

        int limit = Math.Clamp(take, 1, 100);
        var rows = await tasks.OrderByDescending(task => task.Row.Cursor).Take(limit + 1).ToListAsync(ct).ConfigureAwait(false);
        var items = rows.Take(limit).Select(task =>
        {
            var row = task.Row;
            bool live = row.EndedAt == null && task.State != "interrupted";
            return new ChatTaskItem(row.Cursor, row.ConversationId, row.TurnId, row.TraceId,
                row.Title, row.AgentId, task.State,
                row.StartedAt, row.EndedAt, live, live ? row.ApprovalId : null, live && stopping.Contains(row.TurnId));
        }).ToArray();
        return new(items, rows.Count > limit ? items[^1].Cursor : null, pending);
    }

    public async Task<string> GetStopStatusAsync(ChatTaskKey key, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await Exact(Owned(db, key.TenantId, key.UserId), key).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        return row == null ? "not_found" : row.EndedAt != null ? "finished" : "running";
    }

    public async Task InterruptUnfinishedAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        // Another Engine may still own recent rows during rolling restarts.
        // Allow maximum queue (1h), execution (24h) and cleanup/clock margin (1h).
        var cutoff = now.AddHours(-26);
        await db.ChatTasks.Where(row => row.EndedAt == null && row.StartedAt < cutoff)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, "interrupted")
                .SetProperty(row => row.ApprovalId, (string?)null).SetProperty(row => row.EndedAt, now), ct)
            .ConfigureAwait(false);
    }
}
