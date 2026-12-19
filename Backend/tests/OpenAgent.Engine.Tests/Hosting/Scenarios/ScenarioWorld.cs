using OpenAgent.Capabilities.Tests.TestDoubles;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Engine.Abstractions;
using OpenAgent.Engine.Config;
using OpenAgent.Engine.Tests.TestDoubles;
using OpenAgent.Contracts.Configuration;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>场景宿主内的租户配置面：均由进程内存储承载，经平台真实配置服务读取。</summary>
internal sealed class ScenarioWorld
{
    internal required InMemoryAgentConfigRepository Agents { get; init; }

    internal required InMemoryLlmConfigRepository Models { get; init; }

    internal required InMemoryMcpConfigRepository Mcp { get; init; }

    internal required ScenarioSkillStore Skills { get; init; }

    internal required RecordingFileAssetRepository FileAssets { get; init; }

    internal required ScenarioSecrets Secrets { get; init; }

    internal required ScenarioRoleStore Roles { get; init; }

    internal required ScenarioObjectStore Objects { get; init; }

    internal required IRagRegistry Rag { get; init; }

    internal const string TenantA = "tenant-a";

    internal const string TenantB = "tenant-b";

    /// <summary>登记一个租户内的 Agent；Config.TenantId 与租户一致（Skill 绑定会校验归属租户）。</summary>
    internal void SeedAgent(string tenantId, string agentId, Action<AgentConfig> configure)
    {
        Agents.Seed(tenantId, agentId, config =>
        {
            config.TenantId = tenantId;
            configure(config);
        });
    }

    /// <summary>登记一条租户模型连接（指向本地脚本模型）。</summary>
    internal void AddModel(LlmProviderProfile profile) =>
        Models.UpsertAsync(profile.TenantId, profile.Id, profile).GetAwaiter().GetResult();

    /// <summary>
    /// 登记外部 MCP server：凭据以 v1. 引用保存，由平台按租户解析后经 X-API-Key 请求头送达 server。
    /// headerValue 为 null 时不带凭据。
    /// </summary>
    internal McpServerConfig AddMcpServer(
        string tenantId, string name, string url, string headerName = "X-API-Key", string? headerValue = "member",
        string[]? disabledTools = null)
    {
        McpServerConfig server = new()
        {
            Name = name, Url = url, Type = McpServerType.Http, TenantId = tenantId, AgentIds = [],
            DisabledTools = disabledTools ?? []
        };
        if (headerValue is not null)
        {
            server.TokenHeader = headerName;
            server.Token = Secrets.Protect(tenantId, headerValue);
        }
        Mcp.SaveAsync(tenantId, server).GetAwaiter().GetResult();
        return server;
    }
}
