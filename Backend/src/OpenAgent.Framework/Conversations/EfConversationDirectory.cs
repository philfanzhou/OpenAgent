using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Security;
using OpenAgent.Framework.Entities;

namespace OpenAgent.Framework;

internal sealed class EfConversationDirectory(
    IDbContextFactory<OpenAgentDbContext> contexts,
    ICurrentUserContext current,
    ILogger<EfConversationDirectory> logger,
    IConversationCache? cache = null) : IConversationDirectory
{
    private IQueryable<ConversationEntity> Owned(OpenAgentDbContext db, string tenantId)
    {
        bool allowed = current.IsAuthenticated && current.TenantId == tenantId
            && !string.IsNullOrWhiteSpace(tenantId) && !string.IsNullOrWhiteSpace(current.UserId);
        string? partition = allowed ? OwnerPartition.Read(current.UserId!) : null;
        return db.Conversations.Where(c => allowed && c.PartitionId == partition && c.TenantId == tenantId && c.UserId == current.UserId
            && !c.IsDeletedByUser && c.Type == (int)ConversationType.User);
    }

    public async Task<ConversationPage> PageAsync(string tenantId, string? keyword, bool archived, bool favorite,
        ConversationCursor? after, int take, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var query = Owned(db, tenantId).AsNoTracking().Where(c => c.Archived == archived && (!favorite || c.Favorite));
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            string needle = keyword.Trim().ToLowerInvariant();
            query = query.Where(c => (c.ManualTitle ?? c.Title ?? "").ToLower().Contains(needle)
                || c.ConversationId.ToLower().Contains(needle)
                || db.ConversationMessages.Any(m => m.ConversationId == c.ConversationId
                    && m.Content.ToLower().Contains(needle)));
        }

        if (after != null)
        {
            query = query.Where(c => (after.Pinned && !c.Pinned)
                || (after.Pinned == c.Pinned && (c.LastMessageAt < after.LastMessageAt
                    || (c.LastMessageAt == after.LastMessageAt && string.Compare(c.ConversationId, after.ConversationId) > 0))));
        }

        take = Math.Clamp(take, 1, 100);
        var items = await query.OrderByDescending(c => c.Pinned).ThenByDescending(c => c.LastMessageAt)
            .ThenBy(c => c.ConversationId).Take(take + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        ConversationCursor? next = null;
        if (items.Count > take)
        {
            items.RemoveAt(take);
            var last = items[^1];
            next = new(last.Pinned, last.LastMessageAt, last.ConversationId);
        }
        return new(items.Select(c => EfCoreConversationStore.ToRecord(c, [], false)).ToList(), next);
    }

    public async Task<ConversationChangeResult> ChangeAsync(
        string tenantId, string id, ConversationChange change, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var row = await Owned(db, tenantId).SingleOrDefaultAsync(c => c.ConversationId == id, cancellationToken)
            .ConfigureAwait(false);
        if (row == null) return new(id, "not_found");
        if (row.Status == (int)ConversationStatus.Running)
        {
            // Use the same upper bound as task recovery, including queue and cleanup time.
            var cutoff = DateTimeOffset.UtcNow - ExecutionRecoveryWindow.MaxAge;
            if (row.UpdatedAt == default || row.UpdatedAt >= cutoff || row.LastMessageAt >= cutoff
                || await db.ChatTasks.AnyAsync(task => task.TenantId == tenantId && task.UserId == current.UserId
                    && task.ConversationId == id && task.EndedAt == null && task.StartedAt >= cutoff, cancellationToken)
                    .ConfigureAwait(false)) return new(id, "running");
        }

        row.ManualTitle = change.Title?.Trim() ?? row.ManualTitle;
        row.Favorite = change.Favorite ?? row.Favorite;
        row.Pinned = change.Pinned ?? row.Pinned;
        row.Archived = change.Archived ?? row.Archived;
        // A directory edit cannot settle a run or restart its recovery window.
        if (row.Status != (int)ConversationStatus.Running || change.Delete)
            row.UpdatedAt = DateTimeOffset.UtcNow;
        if (change.Delete)
        {
            row.IsDeletedByUser = true;
            row.DeletedAt = row.UpdatedAt;
        }

        row.Version++;
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            return new(id, "conflict");
        }

        if (cache != null)
        {
            try
            {
                await cache.RemoveAsync(tenantId, id, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Conversation cache invalidation failed for {ConversationId}", id);
            }
        }
        return new(id, null);
    }
}
