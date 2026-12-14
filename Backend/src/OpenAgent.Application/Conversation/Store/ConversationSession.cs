using OpenAgent.Contracts.Conversation;

namespace OpenAgent.Application.Conversation.Store;

internal sealed record ConversationSession(
    int CurrentVersion,
    int NextSequence,
    IReadOnlyList<ConversationMessage> History,
    string ContextGeneration = "");
