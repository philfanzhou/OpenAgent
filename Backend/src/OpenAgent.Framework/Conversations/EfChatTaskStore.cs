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
        int limit = Math.Clamp(take, 1, 100);
        var filtered = owned;
        if (conversation != null) filtered = filtered.Where(row => row.ConversationId == conversation);
        if (before != null) filtered = filtered.Where(row => row.Cursor < before);
        if (state != null)
            filtered = state == "interrupted" ? filtered.Where(row => row.EndedAt == null || row.State == "interrupted")
                : filtered.Where(row => row.State == state);

        // Only a presence-dependent filter can move later rows into this page.
        var candidates = state is "queued" or "running" or "waiting_approval" or "interrupted"
            ? filtered : filtered.OrderByDescending(row => row.Cursor).Take(limit + 1);
        var pending = owned.Where(row => row.EndedAt == null && row.State == "waiting_approval");
        var unfinished = await candidates.Where(row => row.EndedAt == null)
            .Select(row => new { row.ConversationId, row.TurnId, row.State })
            .Union(pending.Select(row => new { row.ConversationId, row.TurnId, row.State }))
            .ToListAsync(ct).ConfigureAwait(false);
        // The receiving Engine can accept a stop before the local watcher polls.
        // Check stop intent for both local and remote turns in the same batch.
        var keys = unfinished.Select(row => new ChatTaskKey(tenant, user, row.ConversationId, row.TurnId)).ToArray();
        var observed = new Dictionary<string, ChatTaskSignal>(keys.Length);
        var states = keys.Length == 0 || signals == null ? null : await signals.ReadAsync(keys, ct).ConfigureAwait(false);
        for (int i = 0; i < keys.Length; i++)
        {
            var signal = states?[i] ?? ChatTaskSignal.Missing;
            observed[keys[i].TurnId] = signal != ChatTaskSignal.Stopping && isActive(keys[i])
                ? ChatTaskSignal.Live : signal;
        }
        var missing = observed.Where(item => item.Value == ChatTaskSignal.Missing).Select(item => item.Key).ToArray();
        int count = unfinished.Count(row => row.State == "waiting_approval"
            && observed.GetValueOrDefault(row.TurnId, ChatTaskSignal.Live) == ChatTaskSignal.Live);

        var tasks = filtered.Select(row => new
        {
            Row = row,
            State = row.EndedAt == null && missing.Contains(row.TurnId) ? "interrupted" : row.State
        });
        if (state != null) tasks = tasks.Where(task => task.State == state);
        var rows = await tasks.OrderByDescending(task => task.Row.Cursor).Take(limit + 1).ToListAsync(ct).ConfigureAwait(false);
        var items = rows.Take(limit).Select(task =>
        {
            var row = task.Row;
            var signal = observed.GetValueOrDefault(row.TurnId, ChatTaskSignal.Live);
            bool live = row.EndedAt == null && signal == ChatTaskSignal.Live;
            return new ChatTaskItem(row.Cursor, row.ConversationId, row.TurnId, row.TraceId,
                row.Title, row.AgentId, task.State, row.StartedAt, row.EndedAt, live, live ? row.ApprovalId : null,
                row.EndedAt == null && signal == ChatTaskSignal.Stopping);
        }).ToArray();
        return new(items, rows.Count > limit ? items[^1].Cursor : null, count);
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
        var cutoff = now - ExecutionRecoveryWindow.MaxAge;
        await db.ChatTasks.Where(row => row.EndedAt == null && row.StartedAt < cutoff)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, "interrupted")
                .SetProperty(row => row.ApprovalId, (string?)null).SetProperty(row => row.EndedAt, now), ct)
            .ConfigureAwait(false);
    }
}
