using Microsoft.EntityFrameworkCore;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Framework.Entities;

namespace OpenAgent.Framework.Conversations;

internal sealed class EfChatTaskStore(IDbContextFactory<OpenAgentDbContext> contexts) : IChatTaskStore
{
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    public async Task StartAsync(ChatTaskStart task, string state, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var key = task.Key;
        db.ChatTasks.Add(new()
        {
            TenantId = key.TenantId, UserId = key.UserId, ConversationId = key.ConversationId,
            InstanceId = key.InstanceId, TurnId = key.TurnId, TraceId = task.TraceId, Title = task.Title,
            AgentId = task.AgentId, StartedAt = task.StartedAt, State = state, LeaseUntil = DateTimeOffset.UtcNow + Lease
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private static IQueryable<ChatTaskEntity> Exact(IQueryable<ChatTaskEntity> rows, ChatTaskKey key) =>
        rows.Where(row => row.TenantId == key.TenantId && row.UserId == key.UserId &&
            row.ConversationId == key.ConversationId && row.TurnId == key.TurnId && row.InstanceId == key.InstanceId);

    private static IQueryable<ChatTaskEntity> Owned(OpenAgentDbContext db, string tenant, string user) =>
        db.ChatTasks.AsNoTracking().Where(row => row.TenantId == tenant && row.UserId == user &&
            !db.Conversations.Any(c => c.ConversationId == row.ConversationId &&
                (c.IsDeletedByUser || c.Type != (int)ConversationType.User || c.TenantId != tenant || c.UserId != user)));

    public async Task UpdateAsync(ChatTaskKey key, string state, string? approvalId, bool terminal, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        DateTimeOffset? end = terminal ? now : null;
        await Exact(db.ChatTasks, key).Where(row => row.EndedAt == null && (terminal || row.LeaseUntil > now))
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, state)
                .SetProperty(row => row.ApprovalId, approvalId).SetProperty(row => row.EndedAt, end), ct).ConfigureAwait(false);
    }

    public async Task<ChatTaskPage> ListAsync(string tenant, string user, string? state, string? conversation,
        long? before, int take, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var owned = Owned(db, tenant, user);
        int pending = await owned.CountAsync(row => row.State == "waiting_approval" && row.LeaseUntil > now, ct)
            .ConfigureAwait(false);
        if (conversation != null) owned = owned.Where(row => row.ConversationId == conversation);
        if (before != null) owned = owned.Where(row => row.Cursor < before);
        if (state != null) owned = owned.Where(row =>
            (row.EndedAt == null && row.LeaseUntil <= now ? "interrupted" : row.State) == state);

        int limit = Math.Clamp(take, 1, 100);
        var rows = await owned.OrderByDescending(row => row.Cursor).Take(limit + 1).ToListAsync(ct).ConfigureAwait(false);
        var items = rows.Take(limit).Select(row =>
        {
            bool live = row.EndedAt == null && row.LeaseUntil > now;
            return new ChatTaskItem(row.Cursor, row.ConversationId, row.TurnId, row.InstanceId, row.TraceId,
                row.Title, row.AgentId, !live && row.EndedAt == null ? "interrupted" : row.State,
                row.StartedAt, row.EndedAt, live && !row.StopRequested, live ? row.ApprovalId : null,
                live && row.StopRequested);
        }).ToArray();
        return new(items, rows.Count > limit ? items[^1].Cursor : null, pending);
    }

    public async Task<string> RequestStopAsync(ChatTaskKey key, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = Exact(Owned(db, key.TenantId, key.UserId), key);
        var now = DateTimeOffset.UtcNow;
        int changed = await rows.Where(row => row.EndedAt == null && row.LeaseUntil > now && !row.StopRequested)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.StopRequested, true), ct).ConfigureAwait(false);
        if (changed == 1) return "requested";
        var current = await rows.SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (current == null) return "not_found";
        if (current.EndedAt != null) return "finished";
        return current.LeaseUntil <= now ? "instance_unavailable" : "requested";
    }

    public async Task<IReadOnlyList<ChatTaskKey>> HeartbeatAsync(Guid instanceId, string[] activeTurns, CancellationToken ct)
    {
        if (activeTurns.Length == 0) return [];
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var active = db.ChatTasks.Where(row => row.InstanceId == instanceId && row.EndedAt == null
            && activeTurns.Contains(row.TurnId) && row.LeaseUntil > now);
        await active.ExecuteUpdateAsync(set => set.SetProperty(row => row.LeaseUntil, now + Lease), ct).ConfigureAwait(false);
        return await active.Where(row => row.StopRequested)
            .Select(row => new ChatTaskKey(row.TenantId, row.UserId, row.ConversationId, row.TurnId, row.InstanceId))
            .ToListAsync(ct).ConfigureAwait(false);
    }
}
