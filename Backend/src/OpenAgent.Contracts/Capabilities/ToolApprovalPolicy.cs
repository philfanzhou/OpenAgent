namespace OpenAgent.Contracts.Capabilities;

/// <summary>
/// 工具的审批声明：带此声明的平台工具在授权通过后、实际执行前必须先获得
/// 会话所有者的人工批准（Issue #334 / A08 的最小闭环）。<see cref="BuildPreview"/>
/// 由能力域选择面向用户的预览字段并负责脱敏，返回 JSON 文本。
/// </summary>
public sealed record ToolApprovalPolicy
{
    public required Func<IReadOnlyDictionary<string, object?>, string> BuildPreview { get; init; }

    /// <summary>面向用户的动作说明（如 "发送邮件"），用于审批卡片标题。</summary>
    public string Action { get; init; } = string.Empty;
}
