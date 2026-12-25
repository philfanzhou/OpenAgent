namespace OpenAgent.Contracts.Requests;

public class ChatRequest
{
    public string Message { get; set; } = string.Empty;
    public List<string> FileIds { get; set; } = [];
    public Dictionary<string, object>? Context { get; set; }
}

public class ChatResponse
{
    public string Message { get; set; } = string.Empty;
    public TokenUsage? Usage { get; set; }
    public string? ModelId { get; set; }
    /// <summary>本次调用所属会话。新建会话时由服务端生成并回传，调用方据此续聊、查历史或停止。</summary>
    public string? ConversationId { get; set; }
}
