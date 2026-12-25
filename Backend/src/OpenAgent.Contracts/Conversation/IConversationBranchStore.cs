namespace OpenAgent.Contracts.Conversation;

public sealed record BranchSource(string ConversationId, string MessageId, string Operation);

public sealed record BranchRequest(string MessageId, string Operation, Guid RequestId);

public sealed record BranchResult(
    string? ConversationId = null,
    BranchSource? Source = null,
    IReadOnlyList<string>? FileIds = null,
    bool Created = false,
    string? Error = null);

public interface IConversationBranchStore
{
    Task<BranchResult> CreateAsync(
        string tenantId, string conversationId, BranchRequest request,
        CancellationToken cancellationToken = default);
}
