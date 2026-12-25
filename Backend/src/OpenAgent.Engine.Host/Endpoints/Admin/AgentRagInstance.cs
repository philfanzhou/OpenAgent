using OpenAgent.Contracts.Configuration;

namespace OpenAgent.Engine.Host.Endpoints.Admin;

/// <summary>内嵌在 Agent 配置里的 RAG 实例；AgentId 是它所属的 Agent。</summary>
internal sealed record AgentRagInstance(string AgentId, RagInstanceConfig Instance, string? SourceVersion);

internal sealed record RagBindingRequest(string[] AgentIds, string SourceVersion);
