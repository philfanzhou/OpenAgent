namespace OpenAgent.Contracts.Conversation;

/// <summary>
/// Caller-owned row for access checks and optimistic writes. Unlike pre-admission
/// routing metadata, it is never returned for another user. No history is loaded.
/// </summary>
public sealed record ConversationHeader(
    string TenantId,
    string ConversationId,
    string UserId,
    ConversationType Type,
    ConversationStatus Status,
    bool IsDeletedByUser,
    int Version,
    int MessageCount,
    DateTimeOffset UpdatedAt,
    string? Title)
{
    public static ConversationHeader? FromRecord(ConversationRecord? record) => record == null ? null : new(
        record.TenantId, record.ConversationId, record.UserId, record.Type, record.Status, record.IsDeletedByUser,
        record.Version, record.MessageCount, record.UpdatedAt, record.Title);
}
