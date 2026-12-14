using OpenAgent.Contracts.Conversation;

namespace OpenAgent.Application.Conversation;

/// <summary>Platform coordinates for loading and persisting one conversation.</summary>
internal readonly record struct ConversationContext(
    string? ConversationId,
    string? TenantId,
    string? UserId,
    string? AgentId,
    string? TraceId,
    ConversationType Type)
{
    internal string? TurnId { get; init; }

    internal bool IsValid =>
        !string.IsNullOrEmpty(ConversationId)
        && !string.IsNullOrEmpty(TenantId);
}
