using Moq;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Security;
using OpenAgent.Application.Execution;
using OpenAgent.Capabilities.Security;
using Xunit;

namespace OpenAgent.Application.Tests.Runtime;

public sealed class AgentRuntimeResolverTests
{
    [Theory]
    [InlineData("profile-1", null)]
    [InlineData("", "profile-1")]
    [InlineData("", null)]
    public async Task ResolveAsync_RejectsImageConnectionsForChat(string selected, string? defaultId)
    {
        LlmProviderProfile image = Profile();
        image.Format = ApiFormat.OpenAIImages;
        var config = new AgentConfig
        {
            OpenCode = new OpenCodeConfig
            {
                DefaultLlmProfileId = defaultId,
                Model = new OpenCodeModelConfig
                {
                    Format = image.Format, ModelId = image.ModelId, Endpoint = image.Endpoint
                }
            }
        };
        var resolver = CreateResolver(config, image);
        AgentException error = await Assert.ThrowsAsync<AgentException>(
            () => resolver.ResolveAsync("agent-1", selected, User()));
        Assert.Equal(AgentErrorCode.InvalidRequest, error.ErrorCode);
    }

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

    [Theory]
    [InlineData("mcp")]
    [InlineData("skill")]
    [InlineData("rag")]
    public async Task ResolveAsync_DoesNotApplySelectionsFromAnotherTenant(string resource)
    {
        var config = new AgentConfig { TenantId = "other" };
        if (resource == "mcp") config.Mcp.SelectedServerIds = ["docs"];
        if (resource == "skill") config.Skills.SelectedSkillIds = ["docs"];
        if (resource == "rag") config.Rag.SelectedInstanceKeys = ["docs"];
        var provider = new Mock<IAgentConfigProvider>();
        provider.Setup(item => item.GetConfigAsync("agent-1", "tenant-1", It.IsAny<CancellationToken>())).ReturnsAsync(config);
        var resolver = new AgentRuntimeResolver(provider.Object, new StaticLlmConfigProvider(Profile()),
            new AllowAllAgentAuthorizationService());

        await Assert.ThrowsAsync<TenantDataIsolationException>(() =>
            resolver.ResolveAsync("agent-1", "profile-1", User(), default));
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
    public async Task ResolveAsync_NoProfileSelection_UsesAgentOpenCodeModelModality()
    {
        // 内嵌模型声明 Multimodal 时，执行链路才会把图片附件送入模型；
        // 若此处丢失模态，视觉 Agent 会静默看不到图（见 CreateInlineModel）。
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
                    Modality = ModelModality.Multimodal
                }
            }
        };
        AgentRuntimeResolver resolver = CreateResolver(config, Profile());

        AgentRuntimeProfile result = await resolver.ResolveAsync(
            "agent-1", string.Empty, User(), CancellationToken.None);

        Assert.Equal(ModelModality.Multimodal, result.Model.Modality);
    }

    [Fact]
    public async Task ResolveAsync_NoProfileSelection_InlineModelDefaultsToTextModality()
    {
        // 既有内嵌配置未设置模态时保持 Text，不改变历史 Agent 的行为。
        AgentConfig config = new()
        {
            OpenCode = new OpenCodeConfig
            {
                Model = new OpenCodeModelConfig { ModelId = "inline-model", Endpoint = "https://inline.test", ApiKey = "inline-key" }
            }
        };
        AgentRuntimeResolver resolver = CreateResolver(config, Profile());

        AgentRuntimeProfile result = await resolver.ResolveAsync(
            "agent-1", string.Empty, User(), CancellationToken.None);

        Assert.Equal(ModelModality.Text, result.Model.Modality);
    }

    [Fact]
    public async Task ResolveAsync_NoSelection_PrefersAgentDefaultModelProfile()
    {
        AgentConfig config = new()
        {
            OpenCode = new OpenCodeConfig
            {
                DefaultLlmProfileId = "profile-1",
                Model = new OpenCodeModelConfig { ModelId = "inline-model", Endpoint = "https://inline.test", ApiKey = "inline-key" }
            }
        };
        AgentRuntimeResolver resolver = CreateResolver(config, Profile());

        AgentRuntimeProfile result = await resolver.ResolveAsync(
            "agent-1", string.Empty, User(), CancellationToken.None);

        Assert.Equal("profile-1", result.LlmProfileId);
        Assert.Equal("profile-1", result.Model.Provider);
        Assert.Equal("model-1", result.Model.ModelId);
        Assert.Equal("test-key", result.Model.ApiKey);
    }

    [Fact]
    public async Task ResolveAsync_MissingDefaultModelProfile_FallsBackToInlineModel()
    {
        // 默认模型连接被删除后引用悬空：回落到内嵌模型，而不是让 Agent 无法执行。
        AgentConfig config = new()
        {
            OpenCode = new OpenCodeConfig
            {
                DefaultLlmProfileId = "deleted",
                Model = new OpenCodeModelConfig { ModelId = "inline-model", Endpoint = "https://inline.test", ApiKey = "inline-key" }
            }
        };
        AgentRuntimeResolver resolver = CreateResolver(config, Profile());

        AgentRuntimeProfile result = await resolver.ResolveAsync(
            "agent-1", string.Empty, User(), CancellationToken.None);

        Assert.Equal("inline-model", result.Model.ModelId);
        Assert.Equal("inline-key", result.Model.ApiKey);
    }

    [Fact]
    public async Task ResolveAsync_MissingDefaultModelProfileAndNoInlineModel_Throws()
    {
        AgentConfig config = new() { OpenCode = new OpenCodeConfig { DefaultLlmProfileId = "deleted" } };
        AgentRuntimeResolver resolver = CreateResolver(config, Profile());

        AgentException exception = await Assert.ThrowsAsync<AgentException>(
            () => resolver.ResolveAsync("agent-1", string.Empty, User(), CancellationToken.None));

        Assert.Equal(AgentErrorCode.MissingRequiredField, exception.ErrorCode);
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

    [Fact]
    public async Task ResolveAsync_RestrictedAgent_ThrowsBeforeLoadingConfiguration()
    {
        AgentRuntimeResolver resolver = CreateResolver(null, null, ["agent-1"]);

        AgentException exception = await Assert.ThrowsAsync<AgentException>(
            () => resolver.ResolveAsync("agent-1", "profile-1", User(), CancellationToken.None));

        Assert.Equal(AgentErrorCode.PermissionDenied, exception.ErrorCode);
    }

    [Fact]
    public async Task ResolveAsync_SsoUser_AsksTheRoleStoreWithTheUsersSsoIdentity()
    {
        // A missing identity makes every restricted Agent deny the user, so the store has to see it.
        SsoIdentity sso = new("https://identity.example", "user-1");
        Mock<IRoleAccessStore> roles = new(MockBehavior.Strict);
        roles.Setup(store => store.FindDeniedAgentsAsync("tenant-1", sso, It.IsAny<string[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        AgentRuntimeResolver resolver = CreateResolver(new AgentConfig(), Profile(), roles: roles);
        AgentUserContext user = new() { UserId = "user-1", TenantId = "tenant-1", SsoIdentity = sso };

        await resolver.ResolveAsync("agent-1", "profile-1", user, CancellationToken.None);

        roles.Verify(store => store.FindDeniedAgentsAsync("tenant-1", sso,
            It.Is<string[]>(agentIds => agentIds.Length == 1 && agentIds[0] == "agent-1"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChatAndCapabilitiesFollowAgentPolicyRegardlessOfSsoGrants(bool basic)
    {
        SsoIdentity identity = new(basic ? "urn:openagent:basic" : "https://issuer.example", "user-1");
        AgentUserContext user = new()
        {
            UserId = "user-1", TenantId = "tenant-1",
            SsoIdentity = basic ? null : identity,
            VerifiedBasicIdentity = basic ? identity : null
        };
        Mock<IRoleAccessStore> roles = new(MockBehavior.Strict);
        roles.Setup(r => r.FindDeniedAgentsAsync("tenant-1", identity,
            It.Is<string[]>(ids => ids.Length == 1 && ids[0] == "agent-1"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<string>());
        Mock<ILlmConfigRepository> repository = new();
        repository.Setup(r => r.ListAsync("tenant-1", It.IsAny<CancellationToken>())).ReturnsAsync([Profile()]);
        var gate = new PlatformAgentAuthorizationService(roles.Object);
        ModelCatalog catalog = new(gate, repository.Object);
        Assert.Single(await catalog.ListAsync("tenant-1", user, default));
        await gate.EnsureAgentAuthorizedAsync("agent-1", user, default);
        await gate.EnsureModelAuthorizedAsync("agent-1", new LlmConfig { ModelId = "model-1" }, user, default);

        Assert.True(await gate.IsAuthorizedAsync(new("agent-1", AgentResourceType.Tool, "tool", "invoke"), user, default));
        Assert.True(await gate.IsAuthorizedAsync(new("agent-1", AgentResourceType.Skill, "skill", "use"), user, default));
        roles.Verify(r => r.FindDeniedAgentsAsync("tenant-1", identity, It.IsAny<string[]>(), It.IsAny<CancellationToken>()), Times.Once);
        roles.Setup(r => r.FindDeniedAgentsAsync("tenant-1", identity, It.IsAny<string[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["agent-1"]);
        AgentUserContext formerAdmin = new()
        {
            UserId = user.UserId, TenantId = user.TenantId, SsoIdentity = user.SsoIdentity,
            VerifiedBasicIdentity = user.VerifiedBasicIdentity, Roles = ["Admin"],
            Claims = new Dictionary<string, string> { ["scope"] = "agent.admin" }
        };
        var next = new PlatformAgentAuthorizationService(roles.Object);
        Assert.Single(await new ModelCatalog(next, repository.Object).ListAsync("tenant-1", formerAdmin, default));
        Assert.False(await next.IsAuthorizedAsync(new("agent-1", AgentResourceType.Tool, "tool", "invoke"), formerAdmin, default));
    }

    [Fact]
    public async Task Catalog_OnlyReturnsAuthorizedTenantChoicesWithoutSecrets()
    {
        Mock<ILlmConfigRepository> repository = new();
        repository.Setup(r => r.ListAsync("tenant-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync([Profile(), new LlmProviderProfile { TenantId = "other", Id = "foreign" },
                new LlmProviderProfile { TenantId = "tenant-1", Id = "image", Format = ApiFormat.OpenAIImages }]);
        AgentUserContext user = new() { UserId = "user-1", IsAuthenticated = true, TenantId = "tenant-1" };
        ModelCatalog catalog = new(new AllowAllAgentAuthorizationService(), repository.Object);
        ModelChoice choice = Assert.Single(await catalog.ListAsync("tenant-1", user, default));
        Assert.Equal("profile-1", choice.Id);
        Assert.DoesNotContain("test-key", System.Text.Json.JsonSerializer.Serialize(choice), StringComparison.Ordinal);
        Assert.Empty(await catalog.ListAsync("other", user, default));
        ModelCatalog denied = new(Mock.Of<IAgentAuthorizationService>(), repository.Object);
        Assert.Empty(await denied.ListAsync("tenant-1", user, default));
    }

    private static AgentRuntimeResolver CreateResolver(
        AgentConfig? config,
        LlmProviderProfile? profile,
        IReadOnlyList<string>? denied = null,
        Mock<IRoleAccessStore>? roles = null)
    {
        roles ??= new Mock<IRoleAccessStore>();
        roles.Setup(store => store.FindDeniedAgentsAsync(It.IsAny<string>(), It.IsAny<SsoIdentity?>(),
            It.IsAny<string[]>(), It.IsAny<CancellationToken>())).ReturnsAsync(denied ?? []);
        return new AgentRuntimeResolver(new StaticConfigProvider(config), new StaticLlmConfigProvider(profile),
            new PlatformAgentAuthorizationService(roles.Object));
    }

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
