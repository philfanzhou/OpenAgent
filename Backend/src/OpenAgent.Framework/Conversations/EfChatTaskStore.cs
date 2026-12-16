using Microsoft.EntityFrameworkCore;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Framework.Entities;

namespace OpenAgent.Framework.Conversations;

internal sealed class EfChatTaskStore(IDbContextFactory<OpenAgentDbContext> contexts) : IChatTaskStore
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
        long? before, int take, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var owned = Owned(db, tenant, user);
        int pending = await owned.CountAsync(row => row.State == "waiting_approval" && row.EndedAt == null, ct)
            .ConfigureAwait(false);
        if (conversation != null) owned = owned.Where(row => row.ConversationId == conversation);
        if (before != null) owned = owned.Where(row => row.Cursor < before);
        if (state != null) owned = owned.Where(row => row.State == state);

        int limit = Math.Clamp(take, 1, 100);
        var rows = await owned.OrderByDescending(row => row.Cursor).Take(limit + 1).ToListAsync(ct).ConfigureAwait(false);
        var items = rows.Take(limit).Select(row =>
        {
            bool live = row.EndedAt == null;
            return new ChatTaskItem(row.Cursor, row.ConversationId, row.TurnId, row.TraceId,
                row.Title, row.AgentId, row.State,
                row.StartedAt, row.EndedAt, live, live ? row.ApprovalId : null);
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
        await db.ChatTasks.Where(row => row.EndedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, "interrupted")
                .SetProperty(row => row.ApprovalId, (string?)null).SetProperty(row => row.EndedAt, now), ct)
            .ConfigureAwait(false);
    }
}
