namespace OpenAgent.Engine.Host.Endpoints.Admin;

/// <summary>
/// 设置 MCP server 或 Skill 的归属：空数组表示通用，null 表示未归类（不对任何 Agent 生效）。
/// </summary>
internal sealed record AgentOwnershipRequest(string[]? AgentIds);
