namespace OpenAgent.Contracts.Requests;

/// <summary>
/// 显式创建一个空会话：业务系统先拿到 conversationId，再分多轮发消息。
/// 不传 agentId 时沿用请求头 X-Agent-Id；委托/服务身份必须与其绑定的 Agent 一致。
/// </summary>
public class CreateConversationRequest
{
    public string? AgentId { get; set; }

    /// <summary>可选标题；超过存储截断长度时截断，留空则由后续首轮消息生成。</summary>
    public string? Title { get; set; }
}
