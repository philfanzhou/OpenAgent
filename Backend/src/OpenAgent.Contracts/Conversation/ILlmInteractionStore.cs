namespace OpenAgent.Contracts.Conversation;

public interface ILlmInteractionStore
{
    /// <summary>
    /// 按会话分页获取交互日志，按 StartedAt 升序返回。
    /// </summary>
    Task<IReadOnlyList<LlmInteractionRecord>> ListAsync(
        string tenantId,
        string conversationId,
        int skip,
        int take,
        CancellationToken cancellationToken = default);
}
