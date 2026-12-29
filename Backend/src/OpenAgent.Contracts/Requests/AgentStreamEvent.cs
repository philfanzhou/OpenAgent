using OpenAgent.Contracts.Conversation;
using System.Text.Json.Serialization;

namespace OpenAgent.Contracts.Requests;

public enum AgentStreamEventType
{
    Content,
    Reasoning,
    ToolCall,
    ToolResult,
    Usage,
    /// <summary>update_plan 工具结果后的计划快照事件，Content 为计划 JSON，前端据此渲染任务清单。</summary>
    PlanUpdated,
    RuntimeStarted,
    Compaction,
    ExecutionStatus,
    /// <summary>需审批工具在执行前挂起，Content 为参数预览 JSON，前端据此渲染审批卡片。</summary>
    ApprovalRequested,
    /// <summary>审批已收敛（批准/拒绝/超时/取消），ApprovalState 为终态名称。</summary>
    ApprovalResolved,
    /// <summary>运行时为本轮会话生成了标题，Title 为标题文本；平台在轮次提交时写入会话并经 SSE 下发。</summary>
    TitleUpdated
}

/// <summary>Runtime window occupancy, independent of billable usage.</summary>
public sealed record ContextWindowSnapshot(long Used, long Size, string Source);

public sealed record AgentStreamEvent
{
    [JsonIgnore]
    public string? ResolvedAgentId { get; init; }
    public required AgentStreamEventType Type { get; init; }
    public TurnStep? Step { get; init; }
    public string? Status { get; init; }
    public long? QueueMilliseconds { get; init; }
    public string? Content { get; init; }
    public string? ToolName { get; init; }
    public string? ToolCallId { get; init; }
    public object? ToolArguments { get; init; }
    /// <summary>审批事件携带的审批 ID（approval_requested / approval_resolved）。</summary>
    public string? ApprovalId { get; init; }
    /// <summary>审批终态名称（approval_resolved）：Approved/Denied/Timeout/Cancelled。</summary>
    public string? ApprovalState { get; init; }
    /// <summary>审批超时时间（approval_requested）。</summary>
    public DateTimeOffset? ApprovalExpiresAt { get; init; }
    [JsonIgnore] public bool IsBridgedTool { get; init; }
    [JsonIgnore] public bool IsToolUpdate { get; init; }
    /// <summary>从工具终态补发的调用信息，不能用作计时起点。</summary>
    [JsonIgnore] public bool IsTerminalToolSnapshot { get; init; }
    [JsonIgnore] public bool ToolFailed { get; init; }
    public ContextWindowSnapshot? ContextWindow { get; init; }
    public TokenUsage? Usage { get; init; }
    public ContextSummary? Compaction { get; init; }
    public RuntimeExecutionInfo? Runtime { get; init; }
    public string? ModelId { get; init; }
    /// <summary>TitleUpdated 事件携带的会话标题。</summary>
    public string? Title { get; init; }
    /// <summary>本轮实际使用的追溯键，随 Usage 事件带出并写入 SSE done 帧。</summary>
    public string? TraceId { get; init; }
    /// <summary>本事件所属会话；随终态 Usage 事件发出，供同步聚合回传给调用方。</summary>
    public string? ConversationId { get; init; }
}
