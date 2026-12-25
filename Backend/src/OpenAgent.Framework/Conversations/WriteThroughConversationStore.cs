using Microsoft.Extensions.Logging;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Framework;

/// <summary>
/// Keeps the durable store authoritative and writes a successful mutation to
/// the optional hot cache. Cache failures are observable but never make a
/// committed conversation unavailable.
/// </summary>
internal sealed class WriteThroughConversationStore(
    IConversationStore durable,
    IConversationCache cache,
    ICurrentUserContext currentUser,
    ILogger<WriteThroughConversationStore> logger) : IConversationStore
{
    // A bounded read must not deserialize or populate the full history.
    public Task<IReadOnlyList<ConversationMessage>> GetMessagesAsync(
        string tenantId, string conversationId, int maxMessages, CancellationToken cancellationToken = default) =>
        durable.GetMessagesAsync(tenantId, conversationId, maxMessages, cancellationToken);

    public Task<IReadOnlyList<ConversationMessage>> GetMessagesPagedAsync(
        string tenantId, string conversationId, int skip, int take, CancellationToken cancellationToken = default) =>
        durable.GetMessagesPagedAsync(tenantId, conversationId, skip, take, cancellationToken);

    public Task<ConversationHeader?> GetHeaderAsync(
        string tenantId, string conversationId, CancellationToken cancellationToken = default) =>
        durable.GetHeaderAsync(tenantId, conversationId, cancellationToken);

    // Pre-admission routing must not deserialize a cached full conversation or warm history.
    public Task<ConversationMetadata?> GetMetadataAsync(
        string tenantId, string conversationId, CancellationToken cancellationToken = default) =>
        durable.GetMetadataAsync(tenantId, conversationId, cancellationToken);

    public async Task<ConversationRecord?> GetRecordAsync(
        string tenantId, string conversationId, CancellationToken cancellationToken = default)
    {
        ConversationRecord? cached = await TryGetCachedAsync(tenantId, conversationId, cancellationToken).ConfigureAwait(false);
        if (cached != null)
        {
            return cached;
        }

        ConversationRecord? record = await durable.GetRecordAsync(tenantId, conversationId, cancellationToken).ConfigureAwait(false);
        if (record != null)
        {
            await TrySetCachedAsync(record, cancellationToken).ConfigureAwait(false);
        }
        return record;
    }

    public async Task<bool> CreateAsync(ConversationRecord record, CancellationToken cancellationToken = default)
    {
        bool created = await durable.CreateAsync(record, cancellationToken).ConfigureAwait(false);
        if (created)
        {
            await TrySetCachedAsync(record, cancellationToken).ConfigureAwait(false);
        }
        return created;
    }

    public async Task<AppendResult> AppendMessagesAsync(
        string tenantId, string conversationId, int expectedVersion, IReadOnlyList<ConversationMessage> messages,
        CancellationToken cancellationToken = default)
    {
        AppendResult result = await durable.AppendMessagesAsync(
            tenantId, conversationId, expectedVersion, messages, cancellationToken).ConfigureAwait(false);
        if (result.Success)
        {
            // The session still has to verify its lease before committing the terminal
            // status. Drop the old copy now, even when that second write never happens.
            await TryInvalidateAsync(tenantId, conversationId).ConfigureAwait(false);
        }
        return result;
    }

    public async Task<bool> UpdateStatusAsync(
        string tenantId, string conversationId, ConversationStatus status, int expectedVersion,
        CancellationToken cancellationToken = default)
    {
        bool updated = await durable.UpdateStatusAsync(
            tenantId, conversationId, status, expectedVersion, cancellationToken).ConfigureAwait(false);
        if (updated)
        {
            await TryRefreshAsync(tenantId, conversationId, cancellationToken).ConfigureAwait(false);
        }
        return updated;
    }

    public async Task<bool> UpdateTitleAsync(
        string tenantId, string conversationId, string title, CancellationToken cancellationToken = default)
    {
        bool updated = await durable.UpdateTitleAsync(tenantId, conversationId, title, cancellationToken).ConfigureAwait(false);
        if (updated)
        {
            await TryRefreshAsync(tenantId, conversationId, cancellationToken).ConfigureAwait(false);
        }
        return updated;
    }

    public Task<IReadOnlyList<ConversationRecord>> ListConversationsAsync(
        string tenantId, int skip, int take, CancellationToken cancellationToken = default) =>
        durable.ListConversationsAsync(tenantId, skip, take, cancellationToken);

    public Task<IReadOnlyList<ConversationRecord>> SearchConversationsAsync(
        string tenantId, string keyword, int skip, int take, CancellationToken cancellationToken = default) =>
        durable.SearchConversationsAsync(tenantId, keyword, skip, take, cancellationToken);

    public async Task<bool> SoftDeleteAsync(
        string tenantId, string conversationId, CancellationToken cancellationToken = default)
    {
        bool deleted = await durable.SoftDeleteAsync(tenantId, conversationId, cancellationToken).ConfigureAwait(false);
        if (deleted)
        {
            await TryInvalidateAsync(tenantId, conversationId).ConfigureAwait(false);
        }
        return deleted;
    }

    public async Task<bool> RecordCompressionAsync(
        string tenantId,
        string conversationId,
        ContextSummary summary,
        CancellationToken cancellationToken = default)
    {
        bool recorded = await durable.RecordCompressionAsync(
            tenantId, conversationId, summary, cancellationToken).ConfigureAwait(false);
        if (recorded)
        {
            await TryRefreshAsync(tenantId, conversationId, cancellationToken).ConfigureAwait(false);
        }
        return recorded;
    }

    private async Task TryRefreshAsync(string tenantId, string conversationId, CancellationToken cancellationToken)
    {
        // The mutation has already committed. A failed follow-up SELECT (including
        // cancellation) must not make the caller retry that mutation.
        try
        {
            ConversationRecord? record = await durable.GetRecordAsync(
                tenantId, conversationId, cancellationToken).ConfigureAwait(false);
            if (record != null)
            {
                await TrySetCachedAsync(record, cancellationToken).ConfigureAwait(false);
                return;
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Conversation cache refresh failed for {ConversationId}", conversationId);
        }
        await TryInvalidateAsync(tenantId, conversationId).ConfigureAwait(false);
    }

    private async Task TryInvalidateAsync(string tenantId, string conversationId)
    {
        try
        {
            await cache.RemoveAsync(tenantId, conversationId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Conversation cache invalidation failed for {ConversationId}", conversationId);
        }
    }

    private async Task<ConversationRecord?> TryGetCachedAsync(string tenantId, string conversationId, CancellationToken cancellationToken)
    {
        if (!currentUser.IsAuthenticated
            || string.IsNullOrWhiteSpace(currentUser.UserId)
            || string.IsNullOrWhiteSpace(currentUser.TenantId)
            || !string.Equals(currentUser.TenantId, tenantId, StringComparison.Ordinal))
        {
            return null;
        }

        ConversationRecord? record;
        try
        {
            record = await cache.GetAsync(tenantId, conversationId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Conversation cache read failed for {ConversationId}", conversationId);
            return null;
        }

        if (record == null || record.IsDeletedByUser || record.TenantId != tenantId
            || record.ConversationId != conversationId || record.UserId != currentUser.UserId
            || record.Messages?.Count != record.MessageCount || record.ContextSummaries == null)
        {
            return null;
        }

        // A failed eviction or late refill can leave an older snapshot in Redis.
        // Title and compaction writes do not increment the model history version.
        ConversationHeader? header = await durable.GetHeaderAsync(
            tenantId, conversationId, cancellationToken).ConfigureAwait(false);
        return header == ConversationHeader.FromRecord(record) ? record : null;
    }

    private async Task TrySetCachedAsync(ConversationRecord record, CancellationToken cancellationToken)
    {
        try
        {
            await cache.SetAsync(record, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Conversation cache write failed for {ConversationId}", record.ConversationId);
            await TryInvalidateAsync(record.TenantId, record.ConversationId).ConfigureAwait(false);
        }
    }
}
