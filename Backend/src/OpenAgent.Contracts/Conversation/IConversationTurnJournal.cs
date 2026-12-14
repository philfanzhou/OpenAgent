using OpenAgent.Contracts.Runtime;

namespace OpenAgent.Contracts.Conversation;

public sealed record TurnOperation(string Id, string Name, string State, string? Result);
public sealed record ConversationTurn(string Id, string TraceId, string Input, DateTimeOffset StartedAt,
    string State, IReadOnlyList<TurnOperation> Operations);

public interface IConversationTurnJournal
{
    IConversationTurnWriter Begin(TurnContext turn, string input);
    IConversationTurnWriter Begin(TurnContext turn, Guid turnId, string input) => Begin(turn, input);
    IReadOnlyList<ConversationTurn> Read(string tenantId, string userId, string conversationId);
}

public interface IConversationTurnWriter : IDisposable
{
    string? TurnId => null;
    string Dispatch(string name);
    void Acknowledge(string operationId, string result, bool isError);
    void Finish(string state);
}
