using System.Text.Json.Serialization;
using OpenAgent.Contracts.Conversation;

namespace OpenAgent.Contracts.Requests;

public class AgentRequest
{
    /// <summary>Server-generated identity for this execution, independent of the caller trace.</summary>
    [JsonIgnore] public Guid TurnId { get; private init; } = Guid.NewGuid();
    public required string Query { get; init; }
    public string? AgentId { get; init; }
    public string? LlmProfileId { get; init; }
    public string? RuntimeId { get; init; }
    public string? ConversationId { get; init; }
    public ConversationType ConversationType { get; init; } = ConversationType.User;
    public string? TraceId { get; init; }
    public ClientType ClientType { get; init; } = ClientType.Web;
    public string? IdempotencyKey { get; init; }
    public string? ScopeId { get; init; }
    public Dictionary<string, string>? ExternalContext { get; init; }
    [JsonIgnore]
    public IReadOnlyList<string> FileIds { get; init; } = Array.Empty<string>();

    /// <summary>
    /// 返回一份仅替换了 ConversationId 的副本，其余字段原样保留。
    /// 执行器在未指定会话时据此预先生成 ID 并显式传入，使回传给调用方的 ID 与持久化的一致。
    /// </summary>
    public AgentRequest WithConversationId(string conversationId) => new()
    {
        TurnId = TurnId,
        Query = Query,
        AgentId = AgentId,
        LlmProfileId = LlmProfileId,
        RuntimeId = RuntimeId,
        ConversationId = conversationId,
        ConversationType = ConversationType,
        TraceId = TraceId,
        ClientType = ClientType,
        IdempotencyKey = IdempotencyKey,
        ScopeId = ScopeId,
        ExternalContext = ExternalContext,
        FileIds = FileIds
    };
}

public enum ClientType
{
    Web = 0,
    Mobile = 1,
    Desktop = 2,
    API = 3,
    /// <summary>Microsoft Teams 渠道</summary>
    Teams = 4,
    /// <summary>Microsoft Outlook 邮件渠道</summary>
    Outlook = 5,
    /// <summary>系统触发（Cron/Probe）</summary>
    System = 6
}
