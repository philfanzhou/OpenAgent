using OpenAgent.Contracts.Runtime;
using OpenAgent.Contracts.Requests;

namespace OpenAgent.Contracts.Conversation;

public sealed record TurnOperation(string Id, string Name, string State, string? Result);
public sealed record ConversationTurn(string Id, string TraceId, string Input, DateTimeOffset StartedAt,
    string State, IReadOnlyList<TurnOperation> Operations)
{
    public long? QueueMilliseconds { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
    public string? ErrorCode { get; init; }
    public IReadOnlyList<TurnStep> Steps { get; init; } = [];
}

public sealed record TurnPlanItem(string Step, string Status);
public sealed record TurnStep(string Kind, string Id, int Sequence, string State,
    string? Name = null, string? ToolCallId = null, IReadOnlyList<TurnPlanItem>? Plan = null)
{
    /// <summary>Observed interval between paired tool or approval events. Absent for incomplete or legacy steps.</summary>
    public long? DurationMilliseconds { get; init; }
}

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
    TurnStep? Observe(AgentStreamEvent item) => null;
    void Fail(string code) => Finish("failed");
}
