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
            throw new ArgumentException("Agent id is required.", nameof(agentId));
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
            // 跨租户探测时 GetConfigAsync 同样返回 null；此处保持泛化的 InvalidOperationException，
            // 不区分"不存在"与"存在于其他租户"，避免泄露 Agent 存在性（见 DifferentTenant 测试）。
            ?? throw new InvalidOperationException($"Agent configuration not found: {agentId}");
        ValidateSkillTenant(agentId, config, userContext);

        // 模型解析顺序：请求显式选择的 llmProfileId 优先；未携带时依次回落到
        // Agent 的默认模型连接、OpenCode 内嵌模型；三者都没有才视为配置缺失。
        LlmConfig model;
        if (string.IsNullOrWhiteSpace(llmProfileId))
        {
            LlmProviderProfile? defaultProfile = await ResolveDefaultProfileAsync(
                config, tenantId, cancellationToken).ConfigureAwait(false);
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
                // 有意保持泛化错误：profileId 可能属于其他租户，按 NotFound 区分会泄露其存在性。
                // MODEL-04 场景测试固定了这里"流开始前失败、不触达模型、不创建会话"的安全属性。
                ?? throw new InvalidOperationException($"LLM profile not found: {llmProfileId}");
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
        if (string.IsNullOrWhiteSpace(model.ModelId))
        {
            throw new AgentException(AgentErrorCode.MissingRequiredField, $"LLM model id is empty for agent '{agentId}'.");
        }
        if (string.IsNullOrWhiteSpace(model.Endpoint))
        {
            throw new AgentException(AgentErrorCode.MissingRequiredField, $"LLM endpoint is empty for agent '{agentId}'.");
        }
        if (model.ContextTokens <= 0)
        {
            throw new InvalidOperationException($"LLM context window must be greater than zero for agent '{agentId}'.");
        }
    }

    private static void ValidateSkillTenant(
        string agentId,
        AgentConfig config,
        IAgentUserContext userContext)
    {
        bool hasSkillBinding = config.Skills.EnabledSkills.Count > 0
            || config.Skills.Instances.Count > 0;
        if (hasSkillBinding
            && !string.Equals(config.TenantId, userContext.TenantId, StringComparison.Ordinal))
        {
            throw new TenantDataIsolationException(
                userContext.TenantId,
                config.TenantId,
                $"Agent '{agentId}' cannot use Skills from another tenant.");
        }
    }

}
