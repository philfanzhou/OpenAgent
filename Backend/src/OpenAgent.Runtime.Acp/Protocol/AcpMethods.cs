namespace OpenAgent.Runtime.Acp.Protocol;

public sealed record AcpMethodInfo(string Name, string Direction, bool Notification);
public static class AcpMethods
{
    public const int Version = 1;
    public const string SourceCommit = "1cebe1c01837379abf34dd62b71e9c75bf140669";
    private const string ClientToAgentDirection = "client_to_agent";
    private const string AgentToClientDirection = "agent_to_client";
    public static IReadOnlyList<AcpMethodInfo> All
    {
        get;
    } = Array.AsReadOnly<AcpMethodInfo>([
        new("initialize", ClientToAgentDirection, false),
        new("authenticate", ClientToAgentDirection, false),
        new("session/new", ClientToAgentDirection, false),
        new("session/load", ClientToAgentDirection, false),
        new("session/set_mode", ClientToAgentDirection, false),
        new("session/set_config_option", ClientToAgentDirection, false),
        new("session/prompt", ClientToAgentDirection, false),
        new("session/cancel", ClientToAgentDirection, true),
        new("session/list", ClientToAgentDirection, false),
        new("session/delete", ClientToAgentDirection, false),
        new("session/resume", ClientToAgentDirection, false),
        new("session/close", ClientToAgentDirection, false),
        new("logout", ClientToAgentDirection, false),
        new("session/request_permission", AgentToClientDirection, false),
        new("session/update", AgentToClientDirection, true),
        new("fs/write_text_file", AgentToClientDirection, false),
        new("fs/read_text_file", AgentToClientDirection, false),
        new("terminal/create", AgentToClientDirection, false),
        new("terminal/output", AgentToClientDirection, false),
        new("terminal/release", AgentToClientDirection, false),
        new("terminal/wait_for_exit", AgentToClientDirection, false),
        new("terminal/kill", AgentToClientDirection, false),
        new("elicitation/create", AgentToClientDirection, false),
        new("elicitation/complete", AgentToClientDirection, true),
        new("$/cancel_request", "bidirectional", true),
    ]);
}
