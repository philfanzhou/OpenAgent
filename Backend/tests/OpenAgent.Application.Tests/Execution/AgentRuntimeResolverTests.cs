using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Security;
using OpenAgent.Contracts.Requests;
using OpenAgent.Application.Execution;
using OpenAgent.Capabilities.Security;
using Xunit;

namespace OpenAgent.Application.Tests.Runtime;

public sealed class AgentRuntimeResolverTests
{
    [Fact]
    public async Task ResolveAsync_CombinesAgentWithSelectedTenantModel()
    {
        AgentConfig config = new()
        {
            ContextPolicy = new ContextPolicy { PreserveRecentTurns = 4 }
        };
        AgentRuntimeResolver resolver = CreateResolver(config, Profile());

        AgentRuntimeProfile result = await resolver.ResolveAsync(
            "agent-1", "profile-1", User(), CancellationToken.None);

        Assert.Same(config, result.Config);
        Assert.Equal("model-1", result.Model.ModelId);
        Assert.Equal("test-key", result.Model.ApiKey);
        Assert.Equal(ModelModality.Multimodal, result.Model.Modality);
        Assert.Equal(4, result.Config.ContextPolicy?.PreserveRecentTurns);
    }

    [Fact]
    public async Task ResolveAsync_MissingSelectedModel_Throws()
    {
        AgentRuntimeResolver resolver = CreateResolver(new AgentConfig(), null);

        AgentException exception = await Assert.ThrowsAsync<AgentException>(
            () => resolver.ResolveAsync("agent-1", "missing", User(), CancellationToken.None));

        Assert.Equal(AgentErrorCode.LlmModelNotFound, exception.ErrorCode);
    }

    [Fact]
    public async Task ResolveAsync_DifferentTenant_DoesNotExposeAgent()
    {
        AgentRuntimeResolver resolver = CreateResolver(new AgentConfig(), Profile());
        AgentUserContext foreignUser = new() { UserId = "user-2", TenantId = "tenant-2" };

        AgentException exception = await Assert.ThrowsAsync<AgentException>(
            () => resolver.ResolveAsync("agent-1", "profile-1", foreignUser, CancellationToken.None));

        Assert.Equal(AgentErrorCode.NotFound, exception.ErrorCode);
    }

    [Fact]
    public async Task ResolveAsync_NoProfileSelection_UsesAgentOpenCodeModel()
    {
        AgentConfig config = new()
        {
            OpenCode = new OpenCodeConfig
            {
                Model = new OpenCodeModelConfig
                {
                    ModelId = "glm-5.3",
                    Endpoint = "https://open.bigmodel.test/api/paas/v4",
                    ApiKey = "inline-key",
                    Format = ApiFormat.OpenAIChatCompletions,
                    ContextTokens = 0
                }
            }
        };
        AgentRuntimeResolver resolver = CreateResolver(config, Profile());

        AgentRuntimeProfile result = await resolver.ResolveAsync(
            "agent-1", string.Empty, User(), CancellationToken.None);

        Assert.Equal("glm-5.3", result.Model.ModelId);
        Assert.Equal("inline-key", result.Model.ApiKey);
        Assert.Equal("https://open.bigmodel.test/api/paas/v4", result.Model.Endpoint);
        // 未配置上下文窗口时使用记录的回退值，保证必填校验可通过。
        Assert.Equal(128_000, result.Model.ContextTokens);
    }

    [Fact]
    public async Task ResolveAsync_ProfileSelection_OverridesAgentOpenCodeModel()
    {
        AgentConfig config = new()
        {
            OpenCode = new OpenCodeConfig
            {
                Model = new OpenCodeModelConfig { ModelId = "inline-model", Endpoint = "https://inline.test", ApiKey = "inline-key" }
            }
        };
        AgentRuntimeResolver resolver = CreateResolver(config, Profile());

        AgentRuntimeProfile result = await resolver.ResolveAsync(
            "agent-1", "profile-1", User(), CancellationToken.None);

        Assert.Equal("model-1", result.Model.ModelId);
        Assert.Equal("test-key", result.Model.ApiKey);
    }

    [Fact]
    public async Task ResolveAsync_NoSelectionAndNoInlineModel_Throws()
    {
        AgentRuntimeResolver resolver = CreateResolver(new AgentConfig(), Profile());

        AgentException exception = await Assert.ThrowsAsync<AgentException>(
            () => resolver.ResolveAsync("agent-1", string.Empty, User(), CancellationToken.None));

        Assert.Equal(AgentErrorCode.MissingRequiredField, exception.ErrorCode);
    }

    private static AgentRuntimeResolver CreateResolver(
        AgentConfig? config,
        LlmProviderProfile? profile) => new(
        new StaticConfigProvider(config),
        new StaticLlmConfigProvider(profile),
        new AgentAuthorizationGate(new AllowAllAgentAuthorizationService()));

    private static LlmProviderProfile Profile() => new()
    {
        TenantId = "tenant-1",
        Id = "profile-1",
        ModelId = "model-1",
        ContextTokens = 128_000,
        Endpoint = "https://llm.example.test",
        ApiKey = "test-key",
        Modality = ModelModality.Multimodal
    };

    private static AgentUserContext User() => new() { UserId = "user-1", TenantId = "tenant-1" };

    private sealed class StaticConfigProvider : IAgentConfigProvider
    {
        private readonly AgentConfig? _config;

        public StaticConfigProvider(AgentConfig? config)
        {
            _config = config;
            if (_config != null) _config.TenantId = "tenant-1";
        }

        public Task<AgentConfig?> GetConfigAsync(
            string agentId,
            string tenantId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(string.Equals(tenantId, _config?.TenantId, StringComparison.Ordinal)
                ? _config
                : null);

        public Task<IReadOnlyList<AgentSummary>> ListAgentsAsync(
            string tenantId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentSummary>>([]);
    }

    private sealed class StaticLlmConfigProvider(LlmProviderProfile? profile) : ILlmConfigProvider
    {
        public Task<LlmProviderProfile?> GetAsync(
            string tenantId,
            string profileId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(
                string.Equals(tenantId, profile?.TenantId, StringComparison.Ordinal)
                && string.Equals(profileId, profile!.Id, StringComparison.Ordinal)
                    ? profile
                    : null);

        public Task<IReadOnlyList<LlmProviderProfile>> ListAsync(
            string tenantId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LlmProviderProfile>>([]);
    }
}
