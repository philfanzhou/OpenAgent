using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Moq;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;
using OpenAgent.Engine.Config;
using Xunit;

namespace OpenAgent.Engine.Tests.Config;

public class ConfigurationServiceTests
{
    [Fact]
    public async Task ListAgentsAsync_IssuesOneSummaryQueryWithoutLoadingConfigurations()
    {
        var repository = new Mock<IAgentConfigRepository>(MockBehavior.Strict);
        AgentSummary[] catalog = [new() { TenantId = "tenant-a", AgentId = "support" }];
        repository.Setup(value => value.ListSummariesAsync("tenant-a", default)).ReturnsAsync(catalog);

        Assert.Same(catalog, await CreateManager(repository.Object).ListAgentsAsync("tenant-a"));
        repository.Verify(value => value.ListSummariesAsync("tenant-a", default), Times.Once);
        repository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ListAgentsAsync_DescribesInlineModelWithoutSerializingItsConfiguration()
    {
        var repository = new Mock<IAgentConfigRepository> { CallBase = true };
        AgentConfigEntity embedded = new() { TenantId = "tenant-a", AgentId = "inline" };
        embedded.Config.OpenCode.Model = new() { ApiKey = "private-key", Endpoint = "https://private.example" };
        repository.Setup(r => r.ListAsync("tenant-a", default))
            .ReturnsAsync([embedded, new AgentConfigEntity { TenantId = "tenant-a", AgentId = "external" }]);

        var agents = await CreateManager(repository.Object).ListAgentsAsync("tenant-a");

        Assert.True(agents[0].HasEmbeddedModel);
        Assert.False(agents[1].HasEmbeddedModel);
        string json = System.Text.Json.JsonSerializer.Serialize(agents);
        Assert.DoesNotContain("private", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SaveAsync_StampsTenantOwnershipOnNestedBindings()
    {
        var repository = new RecordingRepository();
        ConfigurationService manager = CreateManager(repository);
        AgentConfigEntity entity = new()
        {
            Config = new AgentConfig
            {
                Mcp = new McpConfig { Servers = [new McpServerConfig { Name = "tools" }] },
                Rag = new RagConfig { Instances = [new RagInstanceConfig { Id = "knowledge" }] },
                Skills = new SkillsConfig { Instances = [new SkillInstanceConfig { Id = "search" }] }
            }
        };

        AgentConfigEntity? saved = await manager.SaveAgentAsync(
            "support", "tenant-a", entity, null);

        Assert.Equal("tenant-a", saved?.TenantId);
        Assert.Equal("tenant-a", saved?.Config.TenantId);
        Assert.Equal("tenant-a", Assert.Single(saved!.Config.Mcp.Servers).TenantId);
        Assert.Equal(["tenant-a"], Assert.Single(saved.Config.Rag.Instances).AllowedTenantIds);
        Assert.Equal(["tenant-a"], Assert.Single(saved.Config.Skills.Instances).AllowedTenantIds);
    }

    [Fact]
    public async Task SaveAgentAsync_DoesNotGrantTenantAccessToRestrictedRag()
    {
        var service = CreateManager(new RecordingRepository());
        var agent = new AgentConfigEntity();
        agent.Config.Rag.Instances = [
            new() { Id = "private", AllowedRoles = ["support"] },
            new() { Id = "user", AllowedUserIds = ["someone"] },
            new() { Id = "group", AllowedGroups = ["team"] }
        ];
        var saved = await service.SaveAgentAsync("support", "tenant-a", agent, null);
        Assert.All(saved!.Config.Rag.Instances, item => Assert.Empty(item.AllowedTenantIds));
    }

    [Fact]
    public async Task SaveAgentAsync_SelectingInlineSkills_PreservesTenantAndAccessRestrictions()
    {
        var agent = new AgentConfigEntity();
        agent.Config.Skills.Instances = [
            new() { Id = "role", AllowedRoles = ["support"] },
            new() { Id = "user", AllowedUserIds = ["someone"] },
            new() { Id = "group", AllowedGroups = ["team"] },
            new() { Id = "tenant", AllowedTenantIds = ["tenant-b"] },
            new() { Id = "foreign", TenantId = "tenant-b" }
        ];
        agent.Config.Skills.SelectedSkillIds = [.. agent.Config.Skills.Instances.Select(skill => skill.Id)];
        var saved = await CreateManager(new RecordingRepository()).SaveAgentAsync("support", "tenant-a", agent, null);

        var skills = saved!.Config.Skills.Instances.ToDictionary(skill => skill.Id);
        Assert.Equal(["support"], skills["role"].AllowedRoles);
        Assert.Equal(["someone"], skills["user"].AllowedUserIds);
        Assert.Equal(["team"], skills["group"].AllowedGroups);
        Assert.Equal(["tenant-b"], skills["tenant"].AllowedTenantIds);
        Assert.Equal("tenant-b", skills["foreign"].TenantId);
        Assert.All(skills.Values, skill => Assert.DoesNotContain("tenant-a", skill.AllowedTenantIds));
    }

    [Fact]
    public async Task GetAsync_DifferentTenant_ReturnsNull()
    {
        var repository = new RecordingRepository();
        ConfigurationService manager = CreateManager(repository);
        await manager.SaveAgentAsync("support", "tenant-a", new AgentConfigEntity(), null);

        AgentConfigEntity? foreign = await manager.GetAgentAsync("support", "tenant-b");

        Assert.Null(foreign);
    }

    private static ConfigurationService CreateManager(IAgentConfigRepository repository) => new(
        repository,
        new Mock<ILlmConfigRepository>().Object,
        new FakeRedisConnectionProvider { IsAvailable = false },
        Options.Create(new AgentConfigSourceOptions()),
        new ConfigurationSecretResolver(new ConfigurationBuilder().Build()),
        NullLogger<ConfigurationService>.Instance);

    private sealed class RecordingRepository : IAgentConfigRepository
    {
        private AgentConfigEntity? _entity;

        public Task<AgentConfigEntity?> GetAsync(
            string tenantId, string agentId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_entity != null
                && _entity.TenantId == tenantId
                && _entity.AgentId == agentId ? _entity : null);

        public Task<IReadOnlyList<AgentConfigEntity>> ListAsync(
            string? tenantId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentConfigEntity>>([]);

        public Task<AgentConfigEntity?> UpsertAsync(
            string tenantId, string agentId, AgentConfigEntity entity, string? expectedVersion,
            CancellationToken cancellationToken = default)
        {
            _entity = entity;
            return Task.FromResult<AgentConfigEntity?>(entity);
        }
    }
}
