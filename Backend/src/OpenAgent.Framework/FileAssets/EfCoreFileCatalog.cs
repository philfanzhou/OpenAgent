using Microsoft.EntityFrameworkCore;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Files;
using OpenAgent.Framework.Entities;

namespace OpenAgent.Framework;

internal sealed class EfCoreFileCatalog(IDbContextFactory<OpenAgentDbContext> contexts) : IFileCatalog
{
    public async Task<bool> OwnsConversationAsync(FileAssetScope scope, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await OwnedConversations(db, scope).AnyAsync(c => c.ConversationId == scope.ConversationId, cancellationToken)
            .ConfigureAwait(false);
    }

    private static IQueryable<ConversationEntity> OwnedConversations(OpenAgentDbContext db, FileAssetScope scope) =>
        db.Conversations.AsNoTracking().Where(c => c.TenantId == scope.TenantId && c.UserId == scope.UserId
            && !c.IsDeletedByUser && c.Type == (int)ConversationType.User);

    public async Task<FileCatalogPage> ListAsync(FileAssetScope scope, string source, string keyword,
        int skip, int take, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        string term = keyword.ToLowerInvariant();
        List<FileCatalogItem> items;
        if (source == "shares")
        {
            var now = DateTimeOffset.UtcNow;
            var shares = db.FileShareLinks.AsNoTracking()
                .Where(s => s.TenantId == scope.TenantId && s.OwnerUserId == scope.UserId);
            if (term.Length != 0)
            {
                shares = shares.Where(s => s.FileName.ToLower().Contains(term) || s.FileId.Contains(term)
                    || s.ShareIdHash.Contains(term) || s.MediaType.ToLower().Contains(term));
            }

            items = await shares.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.ShareIdHash)
                .Skip(skip).Take(take + 1)
                .Select(s => new FileCatalogItem(s.FileId, s.FileName, s.MediaType, s.Length, s.CreatedAt,
                    source, null, null, s.ShareIdHash, s.ExpiresAt,
                    s.RevokedAt != null ? "revoked" : s.ExpiresAt <= now ? "expired" :
                    s.MaxDownloads != null && s.DownloadCount >= s.MaxDownloads ? "exhausted" : "active"))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            bool uploads = source == "uploads";
            var assets = db.FileAssets.AsNoTracking().Where(a => a.TenantId == scope.TenantId
                && a.OwnerUserId == scope.UserId && a.State == (int)FileAssetState.Ready
                && (source == "all" || (a.Source == (int)FileAssetSource.UserUpload) == uploads));
            if (term.Length != 0)
            {
                assets = assets.Where(a => a.FileName.ToLower().Contains(term) || a.FileId.Contains(term)
                    || a.MediaType.ToLower().Contains(term));
            }

            items = await assets.OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.FileId)
                .Skip(skip).Take(take + 1)
                .Select(a => new FileCatalogItem(a.FileId, a.FileName, a.MediaType, a.Length, a.CreatedAt,
                    a.Source == (int)FileAssetSource.UserUpload ? "uploads" : "outputs", null, null, null, null, null))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        }

        int? next = null;
        if (items.Count > take)
        {
            items.RemoveAt(take);
            next = skip + take;
        }
        if (items.Count > 0)
        {
            // Reusing a file must not move its original anchor to the newest conversation.
            string[] ids = items.Select(i => i.FileId).Distinct().ToArray();
            var origins = await (
                from link in db.MessageFileReferences.AsNoTracking()
                join message in db.ConversationMessages.AsNoTracking() on link.MessageId equals message.MessageId
                join conversation in OwnedConversations(db, scope) on message.ConversationId equals conversation.ConversationId
                where ids.Contains(link.FileId)
                group new { link.FileId, link.CreatedAt, message.MessageId, message.ConversationId } by link.FileId into links
                select links.OrderBy(l => l.CreatedAt).ThenBy(l => l.MessageId).First())
                .ToDictionaryAsync(l => l.FileId, cancellationToken).ConfigureAwait(false);
            for (int i = 0; i < items.Count; i++)
            {
                if (origins.TryGetValue(items[i].FileId, out var origin))
                {
                    items[i] = items[i] with { ConversationId = origin.ConversationId, MessageId = origin.MessageId };
                }
            }
        }
        return new(items, next);
    }
}
