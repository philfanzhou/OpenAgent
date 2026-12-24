using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Engine.Hosting.Security;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>
/// 进程内会话存储。所有权校验沿用生产路径：执行期由 ConversationSessionStore.EnsureOwnership
/// 按本轮用户校验，HTTP 端点由 FindOwnedAsync 按租户 + 用户校验；
/// 这里只按租户与会话 ID 定位记录，列表按当前请求用户过滤（与 PostgreSQL 查询一致）。
/// </summary>
internal sealed class ScenarioConversationStore : IConversationStore
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ConversationRecord> _store = new(StringComparer.Ordinal);

    internal int Count => _store.Count;

    /// <summary>直接读取已持久化的记录（不限用户），供测试做跨租户/跨用户断言。</summary>
    internal ConversationRecord? Peek(string tenantId, string conversationId) =>
        _store.GetValueOrDefault(Key(tenantId, conversationId));

    private static string Key(string tenantId, string conversationId) => $"{tenantId}:{conversationId}";

    /// <summary>当前 HTTP 请求的登录用户：列表按其过滤，与生产查询的用户作用域一致。</summary>
    private static string RequestUser()
    {
        HttpContext? context = new HttpContextAccessor().HttpContext;
        return context is null
            ? string.Empty
            : context.User.FindFirst("sub")?.Value ?? context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? context.User.Identity?.Name ?? string.Empty;
    }

    private ConversationRecord? Find(string tenantId, string conversationId) =>
        _store.TryGetValue(Key(tenantId, conversationId), out ConversationRecord? record)
            && !record.IsDeletedByUser ? record : null;

    public Task<IReadOnlyList<ConversationMessage>> GetMessagesAsync(
        string tenantId, string conversationId, int maxMessages, CancellationToken cancellationToken = default) =>
        Task.FromResult(Find(tenantId, conversationId) is { } first
            ? (IReadOnlyList<ConversationMessage>)first.Messages.TakeLast(maxMessages).ToList()
            : Array.Empty<ConversationMessage>());

    public Task<IReadOnlyList<ConversationMessage>> GetMessagesPagedAsync(
        string tenantId, string conversationId, int skip, int take, CancellationToken cancellationToken = default) =>
        Task.FromResult(Find(tenantId, conversationId) is { } paged
            ? (IReadOnlyList<ConversationMessage>)paged.Messages.Skip(skip).Take(take).ToList()
            : Array.Empty<ConversationMessage>());

    public Task<ConversationMetadata?> GetMetadataAsync(
        string tenantId, string conversationId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_store.TryGetValue(Key(tenantId, conversationId), out ConversationRecord? record)
            ? new ConversationMetadata(record.UserId, record.AgentId, record.IsDeletedByUser)
            : null);
    }

    public Task<ConversationRecord?> GetRecordAsync(
        string tenantId, string conversationId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Find(tenantId, conversationId));

    public Task<bool> CreateAsync(ConversationRecord record, CancellationToken cancellationToken = default) =>
        Task.FromResult(_store.TryAdd(Key(record.TenantId, record.ConversationId), record));

    public Task<AppendResult> AppendMessagesAsync(
        string tenantId, string conversationId, int expectedVersion,
        IReadOnlyList<ConversationMessage> messages, CancellationToken cancellationToken = default)
    {
        if (Find(tenantId, conversationId) is not { } record)
        {
            return Task.FromResult(AppendResult.Conflict("Conversation not found"));
        }
        lock (record)
        {
            if (record.Version != expectedVersion)
            {
                return Task.FromResult(AppendResult.Conflict(
                    $"Version conflict: expected {expectedVersion}, actual {record.Version}"));
            }
            HashSet<string> seen = new(record.Messages.Where(message => message.IdempotencyKey != null)
                .Select(message => message.IdempotencyKey!), StringComparer.OrdinalIgnoreCase);
            List<ConversationMessage> fresh = messages
                .Where(message => message.IdempotencyKey == null || seen.Add(message.IdempotencyKey)).ToList();
            record.Messages.AddRange(fresh);
            record.Version++;
            record.MessageCount = record.Messages.Count;
            record.UpdatedAt = DateTimeOffset.UtcNow;
            record.LastMessageAt = fresh.Count > 0 ? fresh[^1].Timestamp : DateTimeOffset.UtcNow;
            return Task.FromResult(AppendResult.Ok(record.Version, record.MessageCount, messages.Count - fresh.Count));
        }
    }

    public Task<bool> UpdateStatusAsync(
        string tenantId, string conversationId, ConversationStatus status,
        int expectedVersion, CancellationToken cancellationToken = default)
    {
        if (Find(tenantId, conversationId) is not { } record || record.Version != expectedVersion)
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
        if (Find(tenantId, conversationId) is not { } record)
        {
            return Task.FromResult(false);
        }
        record.Title = title;
        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<ConversationRecord>> ListConversationsAsync(
        string tenantId, int skip, int take, CancellationToken cancellationToken = default) =>
        Task.FromResult(Query(tenantId, skip, take));

    public Task<IReadOnlyList<ConversationRecord>> SearchConversationsAsync(
        string tenantId, string keyword, int skip, int take, CancellationToken cancellationToken = default) =>
        Task.FromResult(Query(tenantId, skip, take, record =>
            (record.Title is not null && record.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            || record.Messages.Any(message => message.Content is not null
                && message.Content.Contains(keyword, StringComparison.OrdinalIgnoreCase))));

    private IReadOnlyList<ConversationRecord> Query(
        string tenantId, int skip, int take, Func<ConversationRecord, bool>? matches = null)
    {
        // 列表只返回当前请求用户自己的会话；跨租户/跨用户记录不出现在结果里。
        IEnumerable<ConversationRecord> visible = _store.Values
            .Where(record => !record.IsDeletedByUser)
            .Where(record => string.Equals(record.TenantId, tenantId, StringComparison.Ordinal))
            .Where(record => string.Equals(record.UserId, RequestUser(), StringComparison.Ordinal))
            .Where(record => record.Type == ConversationType.User);
        if (matches is not null)
        {
            visible = visible.Where(matches);
        }
        return visible.OrderByDescending(record => record.LastMessageAt).Skip(skip).Take(take)
            .Select(record => record with { Messages = [], ContextSummaries = [] }).ToList();
    }

    public Task<bool> SoftDeleteAsync(
        string tenantId, string conversationId, CancellationToken cancellationToken = default)
    {
        if (Find(tenantId, conversationId) is not { } record)
        {
            return Task.FromResult(false);
        }
        record.IsDeletedByUser = true;
        record.DeletedAt = DateTimeOffset.UtcNow;
        record.UpdatedAt = DateTimeOffset.UtcNow;
        return Task.FromResult(true);
    }

    public Task<bool> RecordCompressionAsync(
        string tenantId, string conversationId, ContextSummary summary, CancellationToken cancellationToken = default)
    {
        if (Find(tenantId, conversationId) is not { } record)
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
}
