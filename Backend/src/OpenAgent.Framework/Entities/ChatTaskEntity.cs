namespace OpenAgent.Framework.Entities;

internal sealed class ChatTaskEntity
{
    public long Cursor { get; init; }
    public required string TenantId { get; init; }
    public required string UserId { get; init; }
    public required string ConversationId { get; init; }
    public required string TurnId { get; init; }
    public required Guid InstanceId { get; init; }
    public required string Title { get; init; }
    public string? AgentId { get; init; }
    public string? TraceId { get; init; }
    public required string State { get; set; }
    public string? ApprovalId { get; set; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset LeaseUntil { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public bool StopRequested { get; set; }
}
