namespace OpenAgent.Contracts.Conversation;

public sealed record ChatTaskKey(string TenantId, string UserId, string ConversationId, string TurnId, Guid InstanceId);
public sealed record ChatTaskStart(ChatTaskKey Key, DateTimeOffset StartedAt, string Title, string? AgentId, string? TraceId);
public sealed record ChatTaskItem(long Cursor, string ConversationId, string TurnId, Guid InstanceId, string? TraceId,
    string Title, string? AgentId, string State, DateTimeOffset StartedAt, DateTimeOffset? EndedAt,
    bool CanStop, string? ApprovalId, bool StopRequested);
public sealed record ChatTaskPage(IReadOnlyList<ChatTaskItem> Items, long? NextCursor, int PendingCount);

/// <summary>Durable projection for user chat streams. Only the instance that owns a run may update its state.</summary>
public interface IChatTaskStore
{
    Task StartAsync(ChatTaskStart task, string state, CancellationToken ct);
    Task UpdateAsync(ChatTaskKey key, string state, string? approvalId, bool terminal, CancellationToken ct);
    Task<ChatTaskPage> ListAsync(string tenant, string user, string? state, string? conversation,
        long? before, int take, CancellationToken ct);
    Task<string> RequestStopAsync(ChatTaskKey key, CancellationToken ct);
    Task<IReadOnlyList<ChatTaskKey>> HeartbeatAsync(Guid instanceId, string[] activeTurns, CancellationToken ct);
}
