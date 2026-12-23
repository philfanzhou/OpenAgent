namespace OpenAgent.Contracts.Configuration;

/// <summary>租户独立保存的运行时配置；模型、Skill 和 MCP 继续按原有入口绑定。</summary>
public sealed class RuntimeProfile
{
    public const string OpenCodeId = "openagent-opencode";
    public const string PiId = "openagent-pi";

    public static bool IsBuiltIn(string id) =>
        string.Equals(id.Trim(), OpenCodeId, StringComparison.OrdinalIgnoreCase)
        || string.Equals(id.Trim(), PiId, StringComparison.OrdinalIgnoreCase);

    public static RuntimeProfile OpenCode() => new() { Id = OpenCodeId, Name = "OpenCode" };
    public static RuntimeProfile Pi() => new() { Id = PiId, Name = "Pi", Provider = "Pi" };

    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Provider { get; set; } = "OpenCode";
    public int TurnTimeoutSeconds { get; set; } = 1800;
}
