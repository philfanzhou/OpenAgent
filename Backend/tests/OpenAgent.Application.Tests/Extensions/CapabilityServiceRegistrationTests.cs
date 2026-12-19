using Moq;
using OpenAgent.Capabilities.Tests.TestDoubles;
using OpenAgent.Contracts.Capabilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Security;
using OpenAgent.Application.Capabilities.Mcp;
using OpenAgent.Capabilities.Rag;
using OpenAgent.Application.Capabilities.Skill;
using OpenAgent.Capabilities.UserProfile;
using OpenAgent.Application.Conversation.Store;
using OpenAgent.Application.Exten;
using OpenAgent.Application.Tests.TestDoubles;
using OpenAgent.Application.Tooling.Abstractions;
using Xunit;

namespace OpenAgent.Application.Tests.Capabilities;

public class CapabilityServiceRegistrationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddAgentApplication_ResolvesConsolidatedCapabilitySources(bool enabled)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IAgentConfigProvider, StaticConfigProvider>();
        services.AddSingleton<ILlmConfigProvider, StaticLlmConfigProvider>();
        services.AddSingleton<ICurrentUserContext, TestUserContext>();
        services.AddSingleton(Mock.Of<IRoleAccessStore>());
        services.AddSingleton<IConversationStore, InMemoryConversationStore>();
        services.AddSingleton<IFileAssetRepository, EmptyFileAssetRepository>();
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        if (!enabled) configuration["BuiltinTools:get_current_user_profile"] = "false";
        services.AddSingleton(configuration);
        services.AddAgentApplication(configuration);

        await using ServiceProvider provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        await using AsyncServiceScope scope = provider.CreateAsyncScope();
        IEnumerable<ICapabilitySource> sources = scope.ServiceProvider
            .GetRequiredService<IEnumerable<ICapabilitySource>>();

        Assert.Contains(sources, source => source is RagCapabilitySource);
        Assert.Equal(enabled, sources.Any(source => source is UserProfileCapabilitySource));
        Assert.DoesNotContain(sources, source => source.GetType().Name.Contains("HttpSkill", StringComparison.Ordinal));
        IEnumerable<OpenAgent.Application.Tooling.Abstractions.IAgentFeatureFactory> features = scope.ServiceProvider
            .GetRequiredService<IEnumerable<OpenAgent.Application.Tooling.Abstractions.IAgentFeatureFactory>>();
        Assert.Contains(features, feature => feature is OpenAgent.Application.Capabilities.Skill.AgentSkillsProviderFactory);
        Assert.Contains(features, feature => feature is OpenAgent.Application.Capabilities.Mcp.McpFeatureFactory);
    }

    [Fact]
    public void AddAgentApplication_RepeatedRegistration_DoesNotAppendOptionsOrFeatureFactories()
    {
        ServiceCollection services = new();
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["FileAssets:MaxFunctionReadBytes"] = "2048"
            }).Build();
        services.AddAgentApplication(configuration);
        int registrations = services.Count;
        using ServiceProvider first = services.BuildServiceProvider();
        long readLimit = first.GetRequiredService<IOptions<FileAssetOptions>>().Value.MaxFunctionReadBytes;

        services.AddAgentApplication(configuration);
        using ServiceProvider repeated = services.BuildServiceProvider();

        Assert.Equal(registrations, services.Count);
        Assert.Equal(readLimit, repeated.GetRequiredService<IOptions<FileAssetOptions>>().Value.MaxFunctionReadBytes);
        Assert.Equal(2, services.Count(descriptor => descriptor.ServiceType == typeof(IAgentFeatureFactory)));
    }

    private sealed class StaticConfigProvider : IAgentConfigProvider
    {
        public Task<AgentConfig> GetConfigAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new AgentConfig());

        public Task<AgentConfig?> GetConfigAsync(
            string agentId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<AgentConfig?>(new AgentConfig());

        public Task<AgentConfig?> GetConfigAsync(
            string agentId,
            string tenantId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<AgentConfig?>(new AgentConfig { TenantId = tenantId });

        public Task<IReadOnlyList<AgentSummary>> ListAgentsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentSummary>>([]);

        public Task<IReadOnlyList<AgentSummary>> ListAgentsAsync(
            string tenantId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentSummary>>([]);
    }

    private sealed class StaticLlmConfigProvider : ILlmConfigProvider
    {
        public Task<LlmProviderProfile?> GetAsync(
            string tenantId,
            string profileId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<LlmProviderProfile?>(null);

        public Task<IReadOnlyList<LlmProviderProfile>> ListAsync(
            string tenantId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LlmProviderProfile>>([]);
    }

    private sealed class TestUserContext : ICurrentUserContext
    {
        public string UserId => "test";
        public string? TenantId => "test-tenant";
        public bool IsAuthenticated => true;
        public IReadOnlyList<string> Roles => [];
        public bool IsInRole(string role) => false;
    }
}
