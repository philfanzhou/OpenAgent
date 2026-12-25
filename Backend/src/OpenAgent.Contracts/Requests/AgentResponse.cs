namespace OpenAgent.Contracts.Requests;

public class AgentResponse
{
    public required string Content { get; init; }
    public TokenUsage? TokenUsage { get; init; }
    public string? ModelId { get; init; }
    public string? TraceId { get; init; }
    /// <summary>
    /// 本次执行所属的会话 ID。未在请求里指定时由执行器新建会话并在此回传，
    /// 调用方据此续聊、查询历史或停止；流式路径的 done 帧已带同一字段。
    /// </summary>
    public string? ConversationId { get; init; }
    public bool Success { get; init; } = true;
    public AgentErrorCode? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}

public class TokenUsage
{
    public int PromptTokens { get; init; }
    public int CompletionTokens { get; init; }
    public int TotalTokens { get; init; }
    public int? CachedInputTokens { get; init; }
    public int? ReasoningTokens { get; init; }
}
