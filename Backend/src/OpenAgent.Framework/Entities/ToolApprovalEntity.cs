namespace OpenAgent.Framework.Entities;

internal sealed class ToolApprovalEntity
{
    public required string ApprovalId { get; init; }
    public required string TenantId { get; init; }
    public required string UserId { get; init; }
    public required string ConversationId { get; init; }
    /// <summary>发起轮次追溯键（TurnContext.TraceId）。</summary>
    public required string TurnId { get; init; }
    public required string ToolName { get; init; }
    public required string CallId { get; init; }
    /// <summary>面向用户的参数预览 JSON（能力域构造并负责脱敏）。</summary>
    public string PreviewJson { get; init; } = string.Empty;
    public int State { get; set; }
    public int Execution { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
    public string? DecidedBy { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public string? ExecutionError { get; set; }
}
