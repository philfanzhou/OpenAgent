using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;
using OpenAgent.Engine.Config;

namespace OpenAgent.Engine.Host.Endpoints.Admin;

internal static class ConfigurationRedactor
{
    internal static AgentConfigEntity Redact(AgentConfigEntity entity)
    {
        var rag = entity.Config.Rag;
        var instances = rag.Instances.Where(item => item.IsAvailableTo(entity.AgentId, entity.AgentId))
            .Select(RedactRag).ToList();
        var hiddenIds = rag.Instances.Where(item => !item.IsAvailableTo(entity.AgentId, entity.AgentId))
            .Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in instances.Where(item => item.AgentIds is { Count: > 0 }))
            item.AgentIds = [entity.AgentId];
        return new AgentConfigEntity
        {
            AgentId = entity.AgentId, TenantId = entity.TenantId, Name = entity.Name,
            Description = entity.Description, CurrentVersion = entity.CurrentVersion, Status = entity.Status,
            Config = new()
            {
                TenantId = entity.Config.TenantId, Instructions = entity.Config.Instructions,
                Skills = RedactSkills(entity), ContextPolicy = entity.Config.ContextPolicy,
                Mcp = RedactMcp(entity), OpenCode = RedactOpenCode(entity.Config.OpenCode),
                Rag = new() { Enabled = rag.Enabled, EnabledRagInstanceIds = [.. rag.EnabledRagInstanceIds.Where(id => !hiddenIds.Contains(id))],
                    SelectedInstanceKeys = rag.SelectedInstanceKeys?.ToList(), Instances = instances }
            }
        };
    }

    internal static OpenCodeConfig RedactOpenCode(OpenCodeConfig config)
    {
        if (config.Model is not { } model)
        {
            return new OpenCodeConfig { DefaultLlmProfileId = config.DefaultLlmProfileId, ImageModels = config.ImageModels };
        }
        return new OpenCodeConfig
        {
            DefaultLlmProfileId = config.DefaultLlmProfileId,
            ImageModels = config.ImageModels,
            Model = new OpenCodeModelConfig
            {
                ModelId = model.ModelId,
                Endpoint = model.Endpoint,
                ApiKey = string.Empty,
                Format = model.Format,
                Temperature = model.Temperature,
                Modality = model.Modality,
                ContextTokens = model.ContextTokens
            }
        };
    }

    // 脱敏后不再带 TenantId，必须在生成响应副本前检查旧内联记录。
    internal static bool VisibleInlineMcp(McpServerConfig server, string tenantId, string agentId) =>
        (string.IsNullOrEmpty(server.TenantId) || server.TenantId == tenantId)
        && AgentOwnership.IsAvailable(server, agentId, legacyBound: true);

    private static McpConfig RedactMcp(AgentConfigEntity entity)
    {
        HashSet<string> current = new(StringComparer.Ordinal) { entity.AgentId };
        return new McpConfig
        {
            SelectedServerIds = entity.Config.Mcp.SelectedServerIds?.ToList(),
            EnabledServerIds = [.. entity.Config.Mcp.EnabledServerIds],
            Servers = [.. entity.Config.Mcp.Servers
                .Where(server => VisibleInlineMcp(server, entity.TenantId, entity.AgentId))
                .Select(server => new McpServerView(server, server.AgentIds, current) { TokenHeader = null, DisabledTools = [.. server.DisabledTools] })]
        };
    }

    private static SkillsConfig RedactSkills(AgentConfigEntity entity)
    {
        HashSet<string> current = new(StringComparer.Ordinal) { entity.AgentId };
        var skills = entity.Config.Skills;
        return new SkillsConfig
        {
            SelectedSkillIds = skills.SelectedSkillIds?.ToList(),
            EnabledSkills = [.. skills.EnabledSkills],
            Instances = [.. skills.Instances
                .Where(skill => (string.IsNullOrEmpty(skill.TenantId) || skill.TenantId == entity.TenantId)
                    && AgentOwnership.IsAvailable(skill, entity.AgentId, legacyBound: true))
                .Select(skill => skill.ForViewer(skill.AgentIds ?? [entity.AgentId], current))]
        };
    }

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
