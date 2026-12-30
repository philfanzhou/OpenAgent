using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Security;
using OpenAgent.Capabilities.Security;

namespace OpenAgent.Application.Execution;

/// <summary>
/// Resolves the Agent and independently selected LLM profile for one execution.
/// </summary>
internal sealed class AgentRuntimeResolver(
    IAgentConfigProvider configs,
    ILlmConfigProvider models,
    IAgentAuthorizationService authorization,
    IAgentAccessBoundary? boundary = null) : IAgentRuntimeResolver
{
    public async Task<AgentRuntimeProfile> ResolveAsync(
        string agentId,
        string llmProfileId,
        IAgentUserContext userContext,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId))
        {
            throw new AgentException(AgentErrorCode.MissingRequiredField, "Agent id is required.");
        }

        if (boundary?.Allows(userContext, agentId) == false)
            throw new AgentException(
                OpenAgent.Contracts.Requests.AgentErrorCode.PermissionDenied, "Agent access denied.");
        string tenantId = userContext.TenantId
            ?? throw new TenantDataIsolationException(
                null,
                null,
                "TenantId is required but not provided");
        await authorization.EnsureAgentAuthorizedAsync(
                agentId,
                userContext,
                cancellationToken)
            .ConfigureAwait(false);
        AgentConfig config = await configs.GetConfigAsync(
                agentId,
                tenantId,
                cancellationToken)
            .ConfigureAwait(false)
            ?? throw new AgentException(AgentErrorCode.NotFound, "Agent was not found.");
        ValidateResourceTenant(agentId, config, userContext);

        // 模型解析顺序：请求显式选择的 llmProfileId 优先；未携带时依次回落到
        // Agent 的默认模型连接、OpenCode 内嵌模型；三者都没有才视为配置缺失。
        LlmConfig model;
        if (string.IsNullOrWhiteSpace(llmProfileId))
        {
            LlmProviderProfile? defaultProfile = await ResolveDefaultProfileAsync(
                config, tenantId, cancellationToken).ConfigureAwait(false);
            llmProfileId = defaultProfile?.Id ?? string.Empty;
            model = defaultProfile is not null
                ? CreateExecutionModel(defaultProfile)
                : CreateInlineModel(config);
        }
        else
        {
            LlmProviderProfile profile = await models.GetAsync(
                    tenantId,
                    llmProfileId,
                    cancellationToken)
                .ConfigureAwait(false)
                ?? throw new AgentException(AgentErrorCode.LlmModelNotFound, "The selected LLM profile was not found.");
            model = CreateExecutionModel(profile);
        }
        await authorization.EnsureModelAuthorizedAsync(
                agentId,
                model,
                userContext,
                cancellationToken)
            .ConfigureAwait(false);

        Validate(agentId, model);
        return new AgentRuntimeProfile
        {
            AgentId = agentId,
            Config = config,
            LlmProfileId = llmProfileId,
            Model = model,
        };
    }

    // 默认模型连接被删除后引用会悬空：此时回落到内嵌模型，而不是让 Agent 无法执行。
    private async Task<LlmProviderProfile?> ResolveDefaultProfileAsync(
        AgentConfig config,
        string tenantId,
        CancellationToken cancellationToken)
    {
        string? profileId = config.OpenCode?.DefaultLlmProfileId;
        if (string.IsNullOrWhiteSpace(profileId))
        {
            return null;
        }
        return await models.GetAsync(tenantId, profileId, cancellationToken).ConfigureAwait(false);
    }

    private static LlmConfig CreateInlineModel(AgentConfig config)
    {
        OpenCodeModelConfig? inline = config.OpenCode?.Model;
        if (inline is null)
        {
            throw new AgentException(AgentErrorCode.MissingRequiredField,
                "此 Agent 未配置默认模型，请选择可用的模型连接或联系管理员。");
        }
        return new LlmConfig
        {
            TenantId = config.TenantId,
            Provider = "opencode",
            Format = inline.Format,
            ModelId = inline.ModelId,
            ApiKey = inline.ApiKey,
            Endpoint = inline.Endpoint,
            Temperature = inline.Temperature,
            // 内嵌模型同样需要声明模态，否则执行链路会按 Text 丢弃图片附件。
            Modality = inline.Modality,
            // 未配置上下文窗口时沿用驱动侧记录的回退值，避免必填项校验把内嵌配置挡下。
            ContextTokens = inline.ContextTokens > 0 ? inline.ContextTokens : 128000
        };
    }

    private static LlmConfig CreateExecutionModel(LlmProviderProfile profile) => new()
    {
        TenantId = profile.TenantId,
        Provider = profile.Id,
        Format = profile.Format,
        ModelId = profile.ModelId,
        ApiKey = profile.ApiKey,
        Endpoint = profile.Endpoint,
        Temperature = profile.Temperature,
        ContextTokens = profile.ContextTokens,
        Modality = profile.Modality
    };

    private static void Validate(string agentId, LlmConfig model)
    {
        if (model.Format.IsImageGeneration())
        {
            throw new AgentException(AgentErrorCode.InvalidRequest, "图片生成连接不能用于聊天，请选择聊天模型。");
        }
        if (string.IsNullOrWhiteSpace(model.ModelId))
        {
            throw new InvalidOperationException($"LLM model id is empty for agent '{agentId}'.");
        }
        if (string.IsNullOrWhiteSpace(model.Endpoint))
        {
            throw new InvalidOperationException($"LLM endpoint is empty for agent '{agentId}'.");
        }
        if (model.ContextTokens <= 0)
        {
            throw new InvalidOperationException($"LLM context window must be greater than zero for agent '{agentId}'.");
        }
    }

    private static void ValidateResourceTenant(
        string agentId,
        AgentConfig config,
        IAgentUserContext userContext)
    {
        bool hasBindings = config.Skills.EnabledSkills.Count > 0
            || config.Skills.Instances.Count > 0
            || config.Skills.SelectedSkillIds is { Count: > 0 }
            || config.Mcp.SelectedServerIds is { Count: > 0 }
            || config.Rag.SelectedInstanceKeys is { Count: > 0 };
        if (hasBindings
            && !string.Equals(config.TenantId, userContext.TenantId, StringComparison.Ordinal))
        {
            throw new TenantDataIsolationException(
                userContext.TenantId,
                config.TenantId,
                $"Agent '{agentId}' cannot use resources from another tenant.");
        }
    }

}
