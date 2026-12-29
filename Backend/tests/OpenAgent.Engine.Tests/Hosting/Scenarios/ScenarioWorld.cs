using OpenAgent.Capabilities.Tests.TestDoubles;
using OpenAgent.Contracts.Capabilities;
using Microsoft.Extensions.Configuration;
using OpenAgent.Engine.Config;
using OpenAgent.Engine.Tests.TestDoubles;
using OpenAgent.Contracts.Configuration;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>场景宿主内的租户配置面：均由进程内存储承载，经平台真实配置服务读取。</summary>
internal sealed class ScenarioWorld(string root) : OpenAgent.Contracts.Conversation.IAccountMemory
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string, string), string> _notes = new();

    public Task<string?> ReadAsync(string tenant, string user, CancellationToken ct) =>
        Task.FromResult(_notes.GetValueOrDefault((tenant, user)));

    public Task WriteAsync(string tenant, string user, string? note, CancellationToken ct)
    {
        if (note == null) _notes.TryRemove((tenant, user), out _);
        else _notes[(tenant, user)] = note;
        return Task.CompletedTask;
    }

    internal ScenarioIdentities Identities { get; } = new();
    internal ScenarioConversationStore Store { get; } = new();
    internal InMemoryAgentConfigRepository Agents { get; } = new();
    internal InMemoryLlmConfigRepository Models { get; } = new();
    internal InMemoryMcpConfigRepository Mcp { get; } = new();
    internal InMemorySkillCatalogStore Skills { get; } = new();
    internal RecordingFileAssetRepository FileAssets { get; } = new();
    internal ConfigurationSecretResolver Secrets { get; } = new(new ConfigurationBuilder().Build());
    internal ScenarioObjectStore Objects { get; } = new(Path.Combine(root, "objects"));
    internal IRagRegistry Rag { get; } = new OpenAgent.Capabilities.Rag.RagRegistry();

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

    internal void SetDefaultModel(ScenarioModel model, string tenantId)
    {
        Models.Seed(model.Profile(tenantId, "default-model"));
        SeedAgent(tenantId, "default", config => config.OpenCode.DefaultLlmProfileId = "default-model");
    }

    internal async Task AddMcpServerAsync(
        string tenantId, string name, string url, string headerValue, string[]? disabledTools = null)
    {
        Mcp.Seed(tenantId, new McpServerConfig
        {
            Name = name, Url = url, Type = McpServerType.Http, TenantId = tenantId, AgentIds = [],
            DisabledTools = disabledTools ?? [],
            TokenHeader = "X-API-Key",
            Token = await Secrets.ProtectAsync(tenantId, headerValue)
        });
    }
}
