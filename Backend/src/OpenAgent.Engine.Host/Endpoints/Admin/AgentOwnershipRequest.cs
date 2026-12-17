namespace OpenAgent.Engine.Host.Endpoints.Admin;

/// <summary>
/// 设置 MCP server 或 Skill 的归属：空数组和 null 均表示恢复通用。
/// </summary>
internal sealed record AgentOwnershipRequest(string[]? AgentIds);
