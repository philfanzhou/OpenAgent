namespace OpenAgent.Contracts.Conversation;

public sealed record ChatTaskKey(string TenantId, string UserId, string ConversationId, string TurnId);
public sealed record ChatTaskStart(ChatTaskKey Key, DateTimeOffset StartedAt, string Title, string? AgentId, string? TraceId);
public sealed record ChatTaskItem(long Cursor, string ConversationId, string TurnId, string? TraceId,
    string Title, string? AgentId, string State, DateTimeOffset StartedAt, DateTimeOffset? EndedAt,
    bool CanStop, string? ApprovalId, bool StopRequested = false);
public sealed record ChatTaskPage(IReadOnlyList<ChatTaskItem> Items, long? NextCursor, int PendingCount);

/// <summary>Durable history for user chat streams.</summary>
public interface IChatTaskStore
{
    Task StartAsync(ChatTaskStart task, string state, CancellationToken ct);
    Task UpdateAsync(ChatTaskKey key, string state, string? approvalId, bool terminal, CancellationToken ct);
    Task<ChatTaskPage> ListAsync(string tenant, string user, string? state, string? conversation,
        long? before, int take, Func<ChatTaskKey, bool> isActive, CancellationToken ct);
    Task<string> GetStopStatusAsync(ChatTaskKey key, CancellationToken ct);
    Task InterruptUnfinishedAsync(CancellationToken ct);
}

public enum ChatTaskSignal { Missing, Live, Stopping, Unavailable }

/// <summary>Ephemeral presence only. A missing signal never authorizes re-execution.</summary>
public interface IChatTaskSignals
{
    Task WatchAsync(ChatTaskKey key, Action stop, CancellationToken execution, CancellationToken ct);
    Task<ChatTaskSignal> RequestStopAsync(ChatTaskKey key, CancellationToken ct);
    Task<ChatTaskSignal[]> ReadAsync(IReadOnlyList<ChatTaskKey> keys, CancellationToken ct);
}
