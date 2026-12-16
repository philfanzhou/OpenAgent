namespace OpenAgent.Contracts.Approvals;

/// <summary>工具审批状态机：Pending 只能单向迁移一次，终态不可再变更。</summary>
public enum ToolApprovalState
{
    Pending = 0,
    Approved = 1,
    Denied = 2,
    Timeout = 3,
    Cancelled = 4
}

/// <summary>批准后的执行结果状态；仅 Approved 记录会更新。</summary>
public enum ToolApprovalExecutionState
{
    NotExecuted = 0,
    Executed = 1,
    Failed = 2
}

/// <summary>
/// 一次待人工审批的工具调用。记录归属（租户/用户/会话/轮次）、工具与调用参数
/// 摘要（PreviewJson，能力域构造并负责脱敏）、状态机当前值与执行结果。
/// </summary>
public sealed record ToolApprovalRecord
{
    public required string ApprovalId { get; init; }
    public required string TenantId { get; init; }
    public required string UserId { get; init; }
    public required string ConversationId { get; init; }
    /// <summary>发起轮次的追溯键（TurnContext.TraceId）。</summary>
    public required string TurnId { get; init; }
    public required string ToolName { get; init; }
    public required string CallId { get; init; }
    /// <summary>面向用户的参数预览 JSON（收件人/主题/正文等），由能力域选择字段。</summary>
    public string PreviewJson { get; init; } = string.Empty;
    public ToolApprovalState State { get; init; }
    public ToolApprovalExecutionState Execution { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    /// <summary>超时时间；到期仍 Pending 的记录按 Timeout 收敛。</summary>
    public DateTimeOffset ExpiresAt { get; init; }
    /// <summary>决策人（用户 ID 或 system:timeout / system:restart 等系统主体）。</summary>
    public string? DecidedBy { get; init; }
    public DateTimeOffset? DecidedAt { get; init; }
    public string? ExecutionError { get; init; }
}

/// <summary>执行层请求创建一次审批所需的最小上下文。</summary>
public sealed record ToolApprovalRequest(
    string TenantId,
    string UserId,
    string ConversationId,
    string TurnId,
    string ToolName,
    string CallId,
    string PreviewJson,
    TimeSpan Timeout);

/// <summary>等待决策的结果：状态与最新记录快照。</summary>
public sealed record ToolApprovalOutcome(ToolApprovalState State, ToolApprovalRecord Record);

/// <summary>决策端点结果：Applied=false 表示记录已非 Pending（重复点击/迟到决策），不触发二次执行。</summary>
public sealed record ToolApprovalDecision(ToolApprovalRecord Approval, bool Applied);

/// <summary>
/// 审批状态机的持久化契约。实现必须保证 Pending→终态的迁移是原子的
/// （例如 UPDATE ... WHERE state=Pending），并发决策只有一次生效。
/// </summary>
public interface IToolApprovalStore
{
    Task<ToolApprovalRecord> CreateAsync(ToolApprovalRecord record, CancellationToken cancellationToken = default);

    Task<ToolApprovalRecord?> GetAsync(string tenantId, string approvalId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ToolApprovalRecord>> ListAsync(string tenantId, string conversationId, CancellationToken cancellationToken = default);

    /// <summary>原子迁移 Pending→终态；返回更新后的记录，未命中（已决策/不存在）返回 null。</summary>
    Task<ToolApprovalRecord?> TransitionAsync(
        string tenantId,
        string approvalId,
        ToolApprovalState from,
        ToolApprovalState to,
        string decidedBy,
        CancellationToken cancellationToken = default);

    Task<bool> MarkExecutionAsync(
        string tenantId,
        string approvalId,
        ToolApprovalExecutionState execution,
        string? error,
        CancellationToken cancellationToken = default);

    /// <summary>启动恢复：把所有残留 Pending 标为 Timeout（进程内等待随重启丢失，新一轮会重新请求审批）。</summary>
    Task<int> MarkInterruptedAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// 审批协调服务：执行侧开闸等待决策，决策侧（HTTP 端点）原子落定。
/// 无持久化实现（IToolApprovalStore 未注册）时退化为进程内状态机，仅用于测试。
/// </summary>
public interface IToolApprovalService
{
    /// <summary>创建 Pending 记录并注册进程内等待；同时返回持久化后的记录（含 ApprovalId）。</summary>
    Task<ToolApprovalRecord> OpenAsync(ToolApprovalRequest request, CancellationToken cancellationToken = default);

    /// <summary>挂起等待决策；超时按 Timeout、轮次取消按 Cancelled 收敛并返回。</summary>
    Task<ToolApprovalOutcome> AwaitAsync(string approvalId, TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>批准后的执行结果回写（Executed/Failed + 错误摘要）。</summary>
    Task ReportExecutionAsync(string tenantId, string approvalId, bool succeeded, string? error, CancellationToken cancellationToken = default);

    /// <summary>用户决策；记录不存在返回 null，已终态返回 Applied=false。</summary>
    Task<ToolApprovalDecision?> DecideAsync(string tenantId, string approvalId, bool approved, string decidedBy, CancellationToken cancellationToken = default);

    Task<ToolApprovalRecord?> GetAsync(string tenantId, string approvalId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ToolApprovalRecord>> ListAsync(string tenantId, string conversationId, CancellationToken cancellationToken = default);

    /// <summary>启动恢复：残留 Pending → Timeout，返回收敛数量。</summary>
    Task<int> SweepInterruptedAsync(CancellationToken cancellationToken = default);
}
