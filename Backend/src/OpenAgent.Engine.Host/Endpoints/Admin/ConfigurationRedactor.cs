using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;

namespace OpenAgent.Engine.Host.Endpoints.Admin;

internal static class ConfigurationRedactor
{
    internal static AgentConfigEntity Redact(AgentConfigEntity entity)
    {
        var rag = entity.Config.Rag;
        var instances = rag.Instances.Where(item => item.IsAvailableTo(entity.AgentId, entity.AgentId))
            .Select(RedactRag).ToList();
        foreach (var item in instances.Where(item => item.AgentIds is { Count: > 0 }))
            item.AgentIds = [entity.AgentId];
        return new AgentConfigEntity
        {
            AgentId = entity.AgentId, TenantId = entity.TenantId, Name = entity.Name,
            Description = entity.Description, CurrentVersion = entity.CurrentVersion, Status = entity.Status,
            Config = new()
            {
                TenantId = entity.Config.TenantId, Instructions = entity.Config.Instructions,
                Skills = entity.Config.Skills, ContextPolicy = entity.Config.ContextPolicy,
                Mcp = RedactMcp(entity), OpenCode = RedactOpenCode(entity.Config.OpenCode),
                Rag = new() { Enabled = rag.Enabled, EnabledRagInstanceIds = rag.EnabledRagInstanceIds, Instances = instances }
            }
        };
    }

    internal static OpenCodeConfig RedactOpenCode(OpenCodeConfig config)
    {
        if (config.Model is not { } model)
        {
            return new OpenCodeConfig { DefaultLlmProfileId = config.DefaultLlmProfileId };
        }
        return new OpenCodeConfig
        {
            DefaultLlmProfileId = config.DefaultLlmProfileId,
            Model = new OpenCodeModelConfig
            {
                ModelId = model.ModelId,
                Endpoint = model.Endpoint,
                ApiKey = string.Empty,
                Format = model.Format,
                Temperature = model.Temperature,
                ContextTokens = model.ContextTokens
            }
        };
    }

    // 脱敏后不再带 TenantId，必须在生成响应副本前检查旧内联记录。
    internal static bool VisibleInlineMcp(McpServerConfig server, string tenantId, string agentId) =>
        (string.IsNullOrEmpty(server.TenantId) || server.TenantId == tenantId)
        && AgentOwnership.IsAvailable(server, agentId, legacyBound: true);

    private static McpConfig RedactMcp(AgentConfigEntity entity) => new()
    {
        EnabledServerIds = [.. entity.Config.Mcp.EnabledServerIds],
        Servers = entity.Config.Mcp.Servers
            .Where(server => VisibleInlineMcp(server, entity.TenantId, entity.AgentId))
            .Select(RedactMcpServer).ToList()
    };

    internal static McpServerConfig RedactMcpServer(McpServerConfig server) => new()
    {
        Name = server.Name,
        Url = server.Url,
        Type = server.Type,
        TokenHeader = server.TokenHeader,
        ProtocolVersion = server.ProtocolVersion,
        AgentIds = server.AgentIds == null ? null : [.. server.AgentIds],
        IsClassified = server.IsClassified
    };

    internal static RagInstanceConfig RedactRag(RagInstanceConfig instance)
    {
        return new RagInstanceConfig
        {
            Id = instance.Id,
            AgentIds = instance.AgentIds,
            Name = instance.Name,
            Enabled = instance.Enabled,
            Type = instance.Type,
            CollectionName = instance.CollectionName,
            ApiEndpoint = instance.ApiEndpoint,
            ApiKeySecretRef = instance.ApiKeySecretRef,
            ApiKey = string.Empty,
            AdapterConfig = instance.AdapterConfig,
            AllowedUserIds = [.. instance.AllowedUserIds],
            AllowedGroups = [.. instance.AllowedGroups],
            AllowedTenantIds = [.. instance.AllowedTenantIds],
            AllowedRoles = [.. instance.AllowedRoles]
        };
    }

    internal static LlmProviderProfile RedactLlm(LlmProviderProfile profile)
    {
        return new LlmProviderProfile
        {
            TenantId = profile.TenantId,
            Id = profile.Id,
            Name = profile.Name,
            Format = profile.Format,
            ModelId = profile.ModelId,
            Endpoint = profile.Endpoint,
            ApiKey = string.Empty,
            Temperature = profile.Temperature,
            ContextTokens = profile.ContextTokens,
            Modality = profile.Modality
        };
    }
}
