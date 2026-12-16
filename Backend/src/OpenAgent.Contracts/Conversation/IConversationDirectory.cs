namespace OpenAgent.Contracts.Conversation;

public sealed record ConversationCursor(bool Pinned, DateTimeOffset LastMessageAt, string ConversationId);

public sealed record ConversationPage(IReadOnlyList<ConversationRecord> Items, ConversationCursor? Next);

public sealed record ConversationChange(
    string[] ConversationIds, string? Title = null, bool? Pinned = null,
    bool? Favorite = null, bool? Archived = null, bool Delete = false)
{
    public bool Valid => ConversationIds is { Length: > 0 and <= 100 }
        && ConversationIds.All(id => !string.IsNullOrWhiteSpace(id) && id.Length <= 64)
        && ConversationIds.Distinct(StringComparer.Ordinal).Count() == ConversationIds.Length
        && (Title is null || (Title.Length <= 512 && !string.IsNullOrWhiteSpace(Title) && ConversationIds.Length == 1))
        && (Delete ? (Title, Pinned, Favorite, Archived) is (null, null, null, null)
                   : (Title, Pinned, Favorite, Archived) is not (null, null, null, null));
}

public sealed record ConversationChangeResult(string ConversationId, string? Error);

public interface IConversationDirectory
{
    Task<ConversationPage> PageAsync(string tenantId, string? keyword, bool archived, bool favorite,
        ConversationCursor? after, int take, CancellationToken cancellationToken);

    Task<ConversationChangeResult> ChangeAsync(string tenantId, string id,
        ConversationChange change, CancellationToken cancellationToken);
}
