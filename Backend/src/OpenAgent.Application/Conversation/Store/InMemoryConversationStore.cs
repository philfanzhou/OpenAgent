using System.Collections.Concurrent;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Application.Conversation.Store;

public sealed class InMemoryConversationStore : IConversationStore
{
    private readonly ConcurrentDictionary<string, ConversationRecord> _store = new(StringComparer.Ordinal);
    private readonly ICurrentUserContext _currentUser;

    public InMemoryConversationStore(ICurrentUserContext currentUser) => _currentUser = currentUser;

    public Task<IReadOnlyList<ConversationMessage>> GetMessagesAsync(
        string tenantId, string conversationId, int maxMessages, CancellationToken cancellationToken = default)
    {
        ConversationRecord? record = GetOwnedRecord(tenantId, conversationId);
        if (record == null)
        {
            return Task.FromResult<IReadOnlyList<ConversationMessage>>(Array.Empty<ConversationMessage>());
        }

        var result = record.Messages.TakeLast(maxMessages).ToList().AsReadOnly();
        return Task.FromResult<IReadOnlyList<ConversationMessage>>(result);
    }

    public Task<IReadOnlyList<ConversationMessage>> GetMessagesPagedAsync(
        string tenantId, string conversationId, int skip, int take, CancellationToken cancellationToken = default)
    {
        ConversationRecord? record = GetOwnedRecord(tenantId, conversationId);
        if (record == null)
        {
            return Task.FromResult<IReadOnlyList<ConversationMessage>>(Array.Empty<ConversationMessage>());
        }

        var result = record.Messages.Skip(skip).Take(take).ToList().AsReadOnly();
        return Task.FromResult<IReadOnlyList<ConversationMessage>>(result);
    }

    public Task<ConversationMetadata?> GetMetadataAsync(
        string tenantId, string conversationId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_store.TryGetValue(BuildKey(tenantId, conversationId), out ConversationRecord? record))
            return Task.FromResult<ConversationMetadata?>(null);
        lock (record)
        {
            return Task.FromResult<ConversationMetadata?>(new(record.UserId, record.AgentId, record.IsDeletedByUser));
        }
    }

    public Task<ConversationHeader?> GetHeaderAsync(
        string tenantId, string conversationId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(ConversationHeader.FromRecord(GetOwnedRecord(tenantId, conversationId)));
    }

    public Task<ConversationRecord?> GetRecordAsync(
        string tenantId, string conversationId, CancellationToken cancellationToken = default) =>
        Task.FromResult(GetOwnedRecord(tenantId, conversationId));

    public Task<bool> CreateAsync(ConversationRecord record, CancellationToken cancellationToken = default)
    {
        if (!HasCurrentTenant(record.TenantId)
            || !string.Equals(record.UserId, _currentUser.UserId, StringComparison.Ordinal))
        {
            return Task.FromResult(false);
        }

        var key = BuildKey(record.TenantId, record.ConversationId);
        var created = _store.TryAdd(key, record);

        return Task.FromResult(created);
    }

    public Task<AppendResult> AppendMessagesAsync(
        string tenantId, string conversationId, int expectedVersion,
        IReadOnlyList<ConversationMessage> messages, CancellationToken cancellationToken = default)
    {
        ConversationRecord? record = GetOwnedRecord(tenantId, conversationId);
        if (record == null)
        {
            return Task.FromResult(AppendResult.Conflict("Conversation not found"));
        }

        lock (record)
        {
            if (record.Version != expectedVersion)
            {
                return Task.FromResult(AppendResult.Conflict($"Version conflict: expected {expectedVersion}, actual {record.Version}"));
            }

            var seenKeys = new HashSet<string>(
                record.Messages
                    .Where(m => m.IdempotencyKey != null)
                    .Select(m => m.IdempotencyKey!),
                StringComparer.OrdinalIgnoreCase);

            var deduplicated = messages.Where(m =>
                m.IdempotencyKey == null || seenKeys.Add(m.IdempotencyKey)).ToList();

            var skippedCount = messages.Count - deduplicated.Count;

            record.Messages.AddRange(deduplicated);
            record.Version++;
            record.MessageCount = record.Messages.Count;
            record.UpdatedAt = DateTimeOffset.UtcNow;
            record.LastMessageAt = deduplicated.Count > 0 ? deduplicated[^1].Timestamp : DateTimeOffset.UtcNow;

            return Task.FromResult(AppendResult.Ok(record.Version, record.MessageCount, skippedCount));
        }
    }

    public Task<bool> UpdateStatusAsync(
        string tenantId, string conversationId, ConversationStatus status,
        int expectedVersion, CancellationToken cancellationToken = default)
    {
        ConversationRecord? record = GetOwnedRecord(tenantId, conversationId);
        if (record == null)
        {
            return Task.FromResult(false);
        }

        if (record.Version != expectedVersion)
        {
            return Task.FromResult(false);
        }

        record.Status = status;
        record.Version++;
        record.UpdatedAt = DateTimeOffset.UtcNow;

        return Task.FromResult(true);
    }

    public Task<bool> UpdateTitleAsync(
        string tenantId, string conversationId, string title, CancellationToken cancellationToken = default)
    {
        ConversationRecord? record = GetOwnedRecord(tenantId, conversationId);
        if (record == null)
        {
            return Task.FromResult(false);
        }

        lock (record)
        {
            record.Title = title;
        }

        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<ConversationRecord>> ListConversationsAsync(
        string tenantId, int skip, int take, CancellationToken cancellationToken = default) =>
        Task.FromResult(QueryConversationHeaders(tenantId, skip, take));

    public Task<IReadOnlyList<ConversationRecord>> SearchConversationsAsync(
        string tenantId, string keyword, int skip, int take, CancellationToken cancellationToken = default) =>
        Task.FromResult(QueryConversationHeaders(tenantId, skip, take, r =>
            (r.Title != null && r.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            || r.Messages.Any(m => m.Content != null && m.Content.Contains(keyword, StringComparison.OrdinalIgnoreCase))));

    private IReadOnlyList<ConversationRecord> QueryConversationHeaders(
        string tenantId, int skip, int take, Func<ConversationRecord, bool>? matches = null)
    {
        if (!HasCurrentTenant(tenantId))
        {
            return Array.Empty<ConversationRecord>();
        }

        var visible = _store.Values
            .Where(r => string.Equals(r.TenantId, tenantId, StringComparison.Ordinal))
            .Where(r => !r.IsDeletedByUser)
            .Where(r => string.Equals(r.UserId, _currentUser.UserId, StringComparison.Ordinal))
            .Where(r => r.Type == ConversationType.User);
        if (matches != null)
        {
            visible = visible.Where(matches);
        }

        return visible.OrderByDescending(r => r.LastMessageAt)
            .Skip(skip)
            .Take(take)
            .Select(r => r with { Messages = [], ContextSummaries = [] })
            .ToList()
            .AsReadOnly();
    }

    public Task<bool> SoftDeleteAsync(
        string tenantId, string conversationId, CancellationToken cancellationToken = default)
    {
        ConversationRecord? record = GetOwnedRecord(tenantId, conversationId);
        if (record == null)
        {
            return Task.FromResult(false);
        }

        record.IsDeletedByUser = true;
        record.DeletedAt = DateTimeOffset.UtcNow;
        record.UpdatedAt = DateTimeOffset.UtcNow;

        return Task.FromResult(true);
    }

    public Task<bool> RecordCompressionAsync(
        string tenantId,
        string conversationId,
        ContextSummary summary,
        CancellationToken cancellationToken = default)
    {
        ConversationRecord? record = GetOwnedRecord(tenantId, conversationId);
        if (record == null)
        {
            return Task.FromResult(false);
        }

        lock (record)
        {
            int existing = record.ContextSummaries.FindIndex(item => item.CompressionId == summary.CompressionId);
            if (existing >= 0) record.ContextSummaries[existing] = summary;
            else record.ContextSummaries.Add(summary);
            record.UpdatedAt = DateTimeOffset.UtcNow;
        }
        return Task.FromResult(true);
    }

    private bool HasCurrentTenant(string tenantId) =>
        _currentUser.IsAuthenticated
        && !string.IsNullOrWhiteSpace(_currentUser.UserId)
        && !string.IsNullOrWhiteSpace(_currentUser.TenantId)
        && string.Equals(_currentUser.TenantId, tenantId, StringComparison.Ordinal);

    private ConversationRecord? GetOwnedRecord(string tenantId, string conversationId) =>
        HasCurrentTenant(tenantId)
        && _store.TryGetValue(BuildKey(tenantId, conversationId), out ConversationRecord? record)
        && !record.IsDeletedByUser
        && string.Equals(record.TenantId, tenantId, StringComparison.Ordinal)
        && string.Equals(record.ConversationId, conversationId, StringComparison.Ordinal)
        && string.Equals(record.UserId, _currentUser.UserId, StringComparison.Ordinal)
            ? record
            : null;

    private static string BuildKey(string tenantId, string conversationId) => $"{tenantId}:{conversationId}";
}
