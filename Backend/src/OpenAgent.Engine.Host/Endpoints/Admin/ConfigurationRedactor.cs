using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;

namespace OpenAgent.Engine.Host.Endpoints.Admin;

internal static class ConfigurationRedactor
{
    internal static AgentConfigEntity Redact(AgentConfigEntity entity)
    {
        // Redacting the response must never modify the repository's configuration.
        var config = entity.Config;
        var visible = config.Rag.Instances.Where(item => item.IsAvailableTo(entity.AgentId, entity.AgentId))
            .Select(RedactRag).ToList();
        foreach (var item in visible.Where(item => item.AgentIds is { Count: > 0 }))
            item.AgentIds = [entity.AgentId];
        return new AgentConfigEntity
        {
            AgentId = entity.AgentId,
            TenantId = entity.TenantId,
            Name = entity.Name,
            Description = entity.Description,
            Status = entity.Status,
            CurrentVersion = entity.CurrentVersion,
            Config = new AgentConfig
            {
                TenantId = config.TenantId,
                Instructions = config.Instructions,
                ContextPolicy = config.ContextPolicy,
                Skills = config.Skills,
                Mcp = RedactMcp(config.Mcp),
                OpenCode = RedactOpenCode(config.OpenCode),
                Rag = new RagConfig
                {
                    Enabled = config.Rag.Enabled,
                    EnabledRagInstanceIds = config.Rag.EnabledRagInstanceIds,
                    Instances = visible
                }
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

    internal static McpConfig RedactMcp(McpConfig config) => new()
    {
        EnabledServerIds = [.. config.EnabledServerIds],
        Servers = config.Servers.Select(RedactMcpServer).ToList()
    };

    internal static McpServerConfig RedactMcpServer(McpServerConfig server) => new()
    {
        Name = server.Name,
        Url = server.Url,
        Type = server.Type,
        TokenHeader = server.TokenHeader,
        DisabledTools = [.. server.DisabledTools],
        Revision = server.Revision,
        ProtocolVersion = server.ProtocolVersion,
        AgentIds = server.AgentIds == null ? null : [.. server.AgentIds],
        IsClassified = server.IsClassified
    };

    internal static RagInstanceConfig RedactRag(RagInstanceConfig instance)
    {
        return new RagInstanceConfig
        {
            Id = instance.Id,
            Revision = instance.Revision ?? Guid.Empty,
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
