namespace OpenAgent.Contracts.Conversation;

/// <summary>
/// Conversation operations exposed to the host. Only detail requests need full history.
/// </summary>
public interface IConversationQueryService
{
    /// <summary>Read caller-owned state. Persistent stores project the header without loading history.</summary>
    async Task<ConversationHeader?> GetHeaderAsync(
        string tenantId, string conversationId, CancellationToken cancellationToken = default) =>
        ConversationHeader.FromRecord(await GetRecordAsync(tenantId, conversationId, cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// List conversation records for a tenant, ordered by LastMessageAt descending.
    /// Returns metadata only (no message bodies). Only conversations belonging to
    /// the current authenticated user (via ICurrentUserContext) are returned.
    /// </summary>
    Task<IReadOnlyList<ConversationRecord>> ListConversationsAsync(
        string tenantId,
        int skip,
        int take,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Search conversations by keyword in message content.
    /// Returns metadata only (no message bodies). Only conversations belonging to
    /// the current authenticated user (via ICurrentUserContext) are searched.
    /// </summary>
    Task<IReadOnlyList<ConversationRecord>> SearchConversationsAsync(
        string tenantId,
        string keyword,
        int skip,
        int take,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Get a single conversation record by ID. Returns null if not found.
    /// </summary>
    Task<ConversationRecord?> GetRecordAsync(
        string tenantId,
        string conversationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 软删除会话：设置 IsDeletedByUser=true，数据保留供审计。
    /// </summary>
    Task<bool> SoftDeleteAsync(
        string tenantId,
        string conversationId,
        CancellationToken cancellationToken = default);
}
