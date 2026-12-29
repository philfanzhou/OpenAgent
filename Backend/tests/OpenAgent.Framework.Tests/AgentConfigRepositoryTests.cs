using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;
using OpenAgent.Framework.Configuration;
using Xunit;

namespace OpenAgent.Framework.Tests;

public class AgentConfigRepositoryTests
{
    [Fact]
    public async Task DefaultAgent_IsCreatedPerTenantAndRetainsBindings()
    {
        await using ServiceProvider services = CreateServices();
        IAgentConfigRepository repository = CreateRepository(services);
        AgentConfigEntity agent = Assert.Single(await repository.ListAsync("tenant-a"));
        Assert.Equal("default", agent.AgentId);
        Assert.Equal(AgentPublishStatus.Published, agent.Status);
        Assert.Empty(agent.Config.Mcp.SelectedServerIds!);
        Assert.Empty(agent.Config.Skills.SelectedSkillIds!);
        Assert.Empty(agent.Config.Rag.SelectedInstanceKeys!);
        agent.Config.Mcp.EnabledServerIds = ["tools"];
        Assert.NotNull(await repository.UpsertAsync("tenant-a", "default", agent, agent.CurrentVersion));
        Assert.Equal("tools", Assert.Single(Assert.Single(await repository.ListAsync("tenant-a")).Config.Mcp.EnabledServerIds));
        AgentConfigEntity other = Assert.IsType<AgentConfigEntity>(await repository.GetAsync("tenant-b", "default"));
        Assert.Empty(other.Config.Mcp.EnabledServerIds);
    }

    [Fact]
    public async Task ListSummariesAsync_ProjectsTenantMetadataAndPreservesDefaultAgentBindings()
    {
        await using ServiceProvider services = CreateServices();
        var repository = CreateRepository(services);
        AgentSummary initial = Assert.Single(await repository.ListSummariesAsync("tenant-a"));
        Assert.Equal("default", initial.AgentId);
        Assert.False(initial.HasEmbeddedModel);
        var config = (await repository.GetAsync("tenant-a", "default"))!;
        config.Config.Mcp.EnabledServerIds = ["enabled"];
        Assert.NotNull(await repository.UpsertAsync("tenant-a", "default", config, initial.CurrentVersion));

        var support = CreateEntity("private instructions");
        support.Name = "Support";
        support.Description = "Customer support";
        support.Status = AgentPublishStatus.Published;
        support.Config.OpenCode.Model = new OpenCodeModelConfig { ModelId = "fast" };
        support.Config.OpenCode.DefaultLlmProfileId = "first";
        Assert.NotNull(await repository.UpsertAsync("tenant-a", "support", support, null));
        var catalog = await repository.ListSummariesAsync("tenant-a");
        Assert.Equal(["default", "support"], catalog.Select(entry => entry.AgentId));
        Assert.Equal("2", catalog[0].CurrentVersion);
        Assert.Equal("enabled", Assert.Single((await repository.GetAsync("tenant-a", "default"))!.Config.Mcp.EnabledServerIds));
        Assert.Equal("tenant-a", catalog[1].TenantId);
        Assert.Equal("Support", catalog[1].Name);
        Assert.Equal("Customer support", catalog[1].Description);
        Assert.Equal((int)AgentPublishStatus.Published, catalog[1].Status);
        Assert.True(catalog[1].HasEmbeddedModel);
        Assert.Equal("first", catalog[1].DefaultLlmProfileId);
        Assert.Equal("default", Assert.Single(await repository.ListSummariesAsync("tenant-b")).AgentId);
        await Assert.ThrowsAsync<ArgumentException>(() => repository.ListSummariesAsync(""));
    }

    [Fact]
    public async Task ListSummariesAsync_SkipsUnrelatedConfigurationButFullReadStillValidatesIt()
    {
        await using ServiceProvider services = CreateServices();
        var repository = CreateRepository(services);
        await repository.UpsertAsync("tenant-a", "support", CreateEntity("instructions"), null);
        var factory = services.GetRequiredService<IDbContextFactory<OpenAgentDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        var row = await db.AgentConfigurations.SingleAsync(item => item.AgentId == "support");
        row.OpenCodeJson = """{"defaultLlmProfileId":"default-model","model":null}""";
        row.SkillsJson = "[]"; // Valid JSON, but not a SkillsConfig.
        await db.SaveChangesAsync();

        var summary = Assert.Single(await repository.ListSummariesAsync("tenant-a"), item => item.AgentId == "support");
        Assert.Equal("default-model", summary.DefaultLlmProfileId);
        Assert.False(summary.HasEmbeddedModel);
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => repository.GetAsync("tenant-a", "support"));
    }

    [Fact]
    public async Task UpsertAsync_RoundTripsColumnsAndNestedConfiguration()
    {
        await using ServiceProvider services = CreateServices();
        IAgentConfigRepository repository = CreateRepository(services);
        AgentConfigEntity entity = CreateEntity("Instructions");
        entity.Name = "Support";
        entity.Description = "Customer support";
        entity.Status = AgentPublishStatus.Published;
        entity.Config.ContextPolicy = new() { PreserveRecentTurns = 3 };
        entity.Config.Mcp.EnabledServerIds = ["tools"];
        entity.Config.Skills.EnabledSkills = ["search"];
        entity.Config.Skills.SelectedSkillIds = [];
        entity.Config.Mcp.SelectedServerIds = ["calendar"];
        entity.Config.Rag.SelectedInstanceKeys = ["external-key"];
        entity.Config.Rag.Instances = [new() { Id = "knowledge", ApiKeySecretRef = "rag:knowledge" }];

        await repository.UpsertAsync("tenant-a", "support", entity, null);
        AgentConfigEntity stored = Assert.IsType<AgentConfigEntity>(
            await repository.GetAsync("tenant-a", "support"));

        Assert.Equal(entity.Name, stored.Name);
        Assert.Equal(entity.Description, stored.Description);
        Assert.Equal(entity.Status, stored.Status);
        Assert.Equal(3, stored.Config.ContextPolicy?.PreserveRecentTurns);
        Assert.Equal("tools", Assert.Single(stored.Config.Mcp.EnabledServerIds));
        Assert.Equal("search", Assert.Single(stored.Config.Skills.EnabledSkills));
        Assert.Empty(stored.Config.Skills.SelectedSkillIds!);
        Assert.Equal(["calendar"], stored.Config.Mcp.SelectedServerIds);
        Assert.Equal(["external-key"], stored.Config.Rag.SelectedInstanceKeys);
        Assert.Equal("rag:knowledge", Assert.Single(stored.Config.Rag.Instances).ApiKeySecretRef);
    }

    [Fact]
    public async Task UpsertAsync_MissingVersion_CannotReplaceConcurrentCreation()
    {
        await using ServiceProvider services = CreateServices();
        IAgentConfigRepository repository = CreateRepository(services);
        Assert.Null(await repository.GetAsync("tenant-a", "support"));
        await repository.UpsertAsync("tenant-a", "support", CreateEntity("winner"), null);

        Assert.Null(await repository.UpsertAsync("tenant-a", "support", CreateEntity("late"), null));
        Assert.Equal("winner", (await repository.GetAsync("tenant-a", "support"))!.Config.Instructions);
    }

    [Fact]
    public async Task UpsertAsync_StaleVersion_PreservesCurrentConfiguration()
    {
        await using ServiceProvider services = CreateServices();
        IAgentConfigRepository repository = CreateRepository(services);
        AgentConfigEntity created = Assert.IsType<AgentConfigEntity>(
            await repository.UpsertAsync(
                "tenant-a",
                "support",
                CreateEntity("initial"),
                expectedVersion: null));
        AgentConfigEntity updated = Assert.IsType<AgentConfigEntity>(
            await repository.UpsertAsync(
                "tenant-a",
                "support",
                CreateEntity("updated"),
                created.CurrentVersion));

        AgentConfigEntity? stale = await repository.UpsertAsync(
            "tenant-a",
            "support",
            CreateEntity("stale"),
            created.CurrentVersion);
        AgentConfigEntity stored = Assert.IsType<AgentConfigEntity>(
            await repository.GetAsync("tenant-a", "support"));

        Assert.Equal("1", created.CurrentVersion);
        Assert.Equal("2", updated.CurrentVersion);
        Assert.Null(stale);
        Assert.Equal("updated", stored.Config.Instructions);
    }

    [Fact]
    public async Task UpsertAsync_SameAgentId_IsolatedByTenant()
    {
        await using ServiceProvider services = CreateServices();
        IAgentConfigRepository repository = CreateRepository(services);
        await repository.UpsertAsync(
            "tenant-a",
            "support",
            CreateEntity("tenant-a"),
            expectedVersion: null);
        AgentConfigEntity foreign = CreateEntity("tenant-b");
        foreign.TenantId = "tenant-b";
        foreign.Config.TenantId = "tenant-b";

        AgentConfigEntity? result = await repository.UpsertAsync(
            "tenant-b",
            "support",
            foreign,
            expectedVersion: null);
        AgentConfigEntity tenantA = Assert.IsType<AgentConfigEntity>(
            await repository.GetAsync("tenant-a", "support"));
        AgentConfigEntity tenantB = Assert.IsType<AgentConfigEntity>(
            await repository.GetAsync("tenant-b", "support"));

        Assert.NotNull(result);
        Assert.Equal("tenant-a", tenantA.Config.Instructions);
        Assert.Equal("tenant-b", tenantB.Config.Instructions);
    }

    [Fact]
    public async Task UpsertAsync_InlineRagApiKey_RejectsPersistence()
    {
        await using ServiceProvider services = CreateServices();
        IAgentConfigRepository repository = CreateRepository(services);
        AgentConfigEntity entity = CreateEntity("secret");
        entity.Config.Rag.Instances.Add(new RagInstanceConfig
        {
            Id = "knowledge",
            ApiKey = "must-not-be-stored"
        });

        ArgumentException exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            repository.UpsertAsync(
                "tenant-a",
                "support",
                entity,
                expectedVersion: null));

        Assert.Contains("encrypted", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(await repository.GetAsync("tenant-a", "support"));
    }

    private static ServiceProvider CreateServices()
    {
        var services = new ServiceCollection();
        services.AddDbContextFactory<OpenAgentDbContext>(options =>
            options.UseInMemoryDatabase(Guid.NewGuid().ToString("N")));
        return services.BuildServiceProvider();
    }

    private static IAgentConfigRepository CreateRepository(ServiceProvider services) =>
        new AgentConfigRepository(
            services.GetRequiredService<IDbContextFactory<OpenAgentDbContext>>());

    private static AgentConfigEntity CreateEntity(string instructions) => new()
    {
        AgentId = "support",
        TenantId = "tenant-a",
        Config = new AgentConfig
        {
            TenantId = "tenant-a",
            Instructions = instructions
        }
    };
}
