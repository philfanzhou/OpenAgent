using Microsoft.EntityFrameworkCore;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Framework.Entities;
using OpenAgent.Framework.Persistence;

namespace OpenAgent.Framework.Conversations;

/// <summary>
/// 按租户、会话读取历史交互日志，按 (StartedAt, CallIndex) 升序分页。
/// </summary>
internal sealed class EfCoreLlmInteractionStore(
    IDbContextFactory<OpenAgentDbContext> contexts) : ILlmInteractionStore
{
    public async Task<IReadOnlyList<LlmInteractionRecord>> ListAsync(
        string tenantId,
        string conversationId,
        int skip,
        int take,
        CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext context = await contexts.CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);
        List<LlmInteractionEntity> entities = await context.LlmInteractions.AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.ConversationId == conversationId)
            .OrderBy(item => item.StartedAt)
            .ThenBy(item => item.CallIndex)
            .Skip(Math.Max(0, skip))
            .Take(Math.Max(0, take))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return entities.Select(ToRecord).ToList().AsReadOnly();
    }

    private static LlmInteractionRecord ToRecord(LlmInteractionEntity entity) => new()
    {
        InteractionId = entity.InteractionId,
        TenantId = entity.TenantId,
        UserId = entity.UserId,
        ConversationId = entity.ConversationId,
        TraceId = entity.TraceId,
        AgentId = entity.AgentId,
        Source = (LlmInteractionSource)entity.Source,
        Provider = entity.Provider,
        ApiFormat = entity.ApiFormat,
        ModelId = entity.ModelId,
        Streamed = entity.Streamed,
        CallIndex = entity.CallIndex,
        RequestJson = entity.RequestJson,
        ResponseJson = entity.ResponseJson,
        TokenUsage = CreateTokenUsage(entity),
        Status = (LlmInteractionStatus)entity.Status,
        ErrorMessage = entity.ErrorMessage,
        StartedAt = entity.StartedAt,
        DurationMs = entity.DurationMs
    };

    private static Contracts.Requests.TokenUsage? CreateTokenUsage(LlmInteractionEntity entity)
    {
        if (entity.PromptTokens == null
            || entity.CompletionTokens == null
            || entity.TotalTokens == null)
        {
            return null;
        }

        return new Contracts.Requests.TokenUsage
        {
            PromptTokens = entity.PromptTokens.Value,
            CompletionTokens = entity.CompletionTokens.Value,
            TotalTokens = entity.TotalTokens.Value,
            CachedInputTokens = entity.CachedInputTokens,
            ReasoningTokens = entity.ReasoningTokens
        };
    }
}
