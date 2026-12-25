using OpenAgent.Contracts.Configuration;
using OpenAgent.Engine.Config;
using OpenAgent.Engine.Tests.TestDoubles;
using Xunit;

namespace OpenAgent.Engine.Tests.Config;

public class ResourceOwnershipTests
{
    private const string Tenant = "tenant-a";

    // agent-b 对当前用户无权限。
    private static readonly AccessScope OnlyAgentA = new(
        new HashSet<string>(StringComparer.Ordinal) { "agent-a", "agent-b" },
        new HashSet<string>(StringComparer.Ordinal) { "agent-a" });

    private static readonly AccessScope AllAgents = new(
        new HashSet<string>(StringComparer.Ordinal) { "agent-a", "agent-b" },
        new HashSet<string>(StringComparer.Ordinal) { "agent-a", "agent-b" });

    [Fact]
    public async Task ListMcpAsync_ReportsEffectiveOwnersAndHidesInaccessibleServers()
    {
        Fixture fixture = new();
        fixture.Agents.Seed(Tenant, "agent-a", config => config.Mcp.EnabledServerIds = ["legacy"]);
        fixture.Mcp.Seed(Tenant, Server("legacy", null, null));
        fixture.Mcp.Seed(Tenant, Server("generic", [], true));
        fixture.Mcp.Seed(Tenant, Server("shared", ["agent-a", "agent-b"], true));
        fixture.Mcp.Seed(Tenant, Server("hidden", ["agent-b"], true));
        fixture.Mcp.Seed(Tenant, Server("unassigned", null, null));

        var listed = await fixture.Ownership.ListMcpAsync(Tenant, OnlyAgentA, CancellationToken.None);

        Assert.Equal(["generic", "legacy", "shared", "unassigned"], listed.Select(server => server.Name));
        Assert.Equal([], listed[0].AgentIds);
        // 未归类但仍有旧绑定的 server 显示为归属 agent-a；响应里不出现无权限的 agent-b。
        Assert.Equal(["agent-a"], listed[1].AgentIds);
        Assert.Equal(["agent-a"], listed[2].AgentIds);
        Assert.False(listed[2].CanEditDefinition);
        Assert.True(listed[0].CanEditDefinition);
        Assert.Equal([], listed[3].AgentIds);
        Assert.Contains(await fixture.Ownership.ListMcpAsync(Tenant, AllAgents, CancellationToken.None),
            server => server.Name == "hidden");
    }

    [Fact]
    public async Task AgentSelection_SkipsMcpWhenLegacyDefinitionBelongsToAnotherTenant()
    {
        Fixture fixture = new();
        var server = Server("foreign", [], true);
        server.TenantId = "tenant-b";
        fixture.Mcp.Seed(Tenant, server);
        fixture.Agents.Seed(Tenant, "agent-a", config => config.Mcp.SelectedServerIds = ["foreign"]);
        var view = (await fixture.Agents.GetAsync(Tenant, "agent-a"))!;

        Assert.Empty(await fixture.Ownership.ListMcpAsync(Tenant, OnlyAgentA, CancellationToken.None));
        Assert.False(await fixture.Ownership.FilterAgentResourcesAsync(view, CancellationToken.None));
        Assert.Empty(view.Config.Mcp.SelectedServerIds!);
    }

    [Fact]
    public async Task SaveMcpAsync_WithoutOwnership_KeepsStoredOwnership()
    {
        Fixture fixture = new();
        fixture.Mcp.Seed(Tenant, Server("owned", ["agent-a"], true));
        fixture.Mcp.Seed(Tenant, Server("unclassified", null, null));

        McpServerConfig owned = await NotNull(fixture.Ownership.SaveMcpAsync(
            Tenant, new McpServerConfig { Name = "owned", Url = "https://edited.test" }, OnlyAgentA, CancellationToken.None));
        McpServerConfig unclassified = await NotNull(fixture.Ownership.SaveMcpAsync(
            Tenant, new McpServerConfig { Name = "unclassified", Url = "https://edited.test" }, OnlyAgentA, CancellationToken.None));

        Assert.Equal(["agent-a"], owned.AgentIds);
        Assert.Equal([], unclassified.AgentIds);
        Assert.Null((await fixture.Mcp.GetAsync(Tenant, "unclassified"))!.IsClassified);
    }

    [Fact]
    public async Task SaveMcpAsync_NewServerWithoutOwnership_BecomesGeneric()
    {
        Fixture fixture = new();

        McpServerConfig saved = await NotNull(fixture.Ownership.SaveMcpAsync(
            Tenant, new McpServerConfig { Name = "new", Url = "https://new.test" }, OnlyAgentA, CancellationToken.None));

        Assert.Equal([], saved.AgentIds);
        Assert.True(saved.IsClassified);
    }

    [Fact]
    public async Task SaveMcpAsync_RejectsSharedDefinitionEditsWhenAnyOwnerIsInaccessible()
    {
        Fixture fixture = new();
        fixture.Mcp.Seed(Tenant, Server("shared", ["agent-a", "agent-b"], true));

        var error = await Assert.ThrowsAsync<ResourceOwnershipException>(() => fixture.Ownership.SaveMcpAsync(
            Tenant, new McpServerConfig { Name = "shared", Url = "https://edited.test", AgentIds = ["agent-a"] },
            OnlyAgentA, CancellationToken.None));

        Assert.True(error.Forbidden);
        Assert.Equal(["agent-a", "agent-b"], (await fixture.Mcp.GetAsync(Tenant, "shared"))!.AgentIds);
    }

    [Fact]
    public async Task SaveMcpAsync_WithInaccessibleAgent_Throws()
    {
        Fixture fixture = new();

        await Assert.ThrowsAsync<ResourceOwnershipException>(() => fixture.Ownership.SaveMcpAsync(
            Tenant, new McpServerConfig { Name = "new", Url = "https://new.test", AgentIds = ["agent-b"] },
            OnlyAgentA, CancellationToken.None));
        Assert.Null(await fixture.Mcp.GetAsync(Tenant, "new"));
    }

    [Fact]
    public async Task SaveMcpAsync_InvisibleServer_ReturnsNullAndKeepsDefinition()
    {
        Fixture fixture = new();
        fixture.Mcp.Seed(Tenant, Server("hidden", ["agent-b"], true));

        McpServerConfig? saved = await fixture.Ownership.SaveMcpAsync(
            Tenant, new McpServerConfig { Name = "hidden", Url = "https://edited.test" }, OnlyAgentA, CancellationToken.None);

        Assert.Null(saved);
        Assert.Equal("https://hidden.test", (await fixture.Mcp.GetAsync(Tenant, "hidden"))!.Url);
    }

    [Fact]
    public async Task SetMcpAgentsAsync_UnassigningLegacyBoundServer_MakesItGeneric()
    {
        Fixture fixture = new();
        fixture.Agents.Seed(Tenant, "agent-a", config => config.Mcp.EnabledServerIds = ["legacy"]);
        fixture.Mcp.Seed(Tenant, Server("legacy", null, null));

        var updated = await NotNull(fixture.Ownership.SetMcpAgentsAsync(
            Tenant, "legacy", null, OnlyAgentA, CancellationToken.None));

        // 显式解除后不再回退到旧绑定。
        Assert.Equal([], updated.AgentIds);
        McpServerConfig stored = (await fixture.Mcp.GetAsync(Tenant, "legacy"))!;
        Assert.Equal([], stored.AgentIds);
        Assert.True(stored.IsClassified);
        Assert.True(AgentOwnership.IsAvailable(stored, "agent-a", legacyBound: true));
    }

    [Fact]
    public async Task SetMcpAgentsAsync_LegacyOwnersAreEffectiveAndHiddenOwnersArePreserved()
    {
        Fixture fixture = new();
        fixture.Agents.Seed(Tenant, "agent-a", config => config.Mcp.EnabledServerIds = ["legacy"]);
        fixture.Agents.Seed(Tenant, "agent-b", config => config.Mcp.EnabledServerIds = ["LEGACY"]);
        fixture.Mcp.Seed(Tenant, Server("legacy", null, null));

        var shared = await fixture.Ownership.GetMcpAsync(Tenant, "legacy", AllAgents, default);
        Assert.Equal(["agent-a", "agent-b"], shared!.AgentIds);
        Assert.True(shared.CanEditDefinition);
        var partial = await fixture.Ownership.GetMcpAsync(Tenant, "legacy", OnlyAgentA, default);
        Assert.Equal(["agent-a"], partial!.AgentIds);
        Assert.False(partial.CanEditDefinition);
        var error = await Assert.ThrowsAsync<ResourceOwnershipException>(() =>
            fixture.Ownership.SetMcpAgentsAsync(Tenant, "legacy", [], OnlyAgentA, default));
        Assert.True(error.Forbidden);
        Assert.Null((await fixture.Mcp.GetAsync(Tenant, "legacy"))!.AgentIds);
        var updated = await fixture.Ownership.SetMcpAgentsAsync(Tenant, "legacy", ["agent-a"], OnlyAgentA, default);
        Assert.Equal(["agent-a"], updated!.AgentIds);
        Assert.False(updated.CanEditDefinition);
        var stored = (await fixture.Mcp.GetAsync(Tenant, "legacy"))!;
        Assert.Equal(["agent-a", "agent-b"], stored.AgentIds);
        Assert.True(AgentOwnership.IsAvailable(stored, "agent-b", legacyBound: false));
    }

    [Fact]
    public async Task SetMcpAgentsAsync_InvisibleServer_ReturnsNull()
    {
        Fixture fixture = new();
        fixture.Mcp.Seed(Tenant, Server("hidden", ["agent-b"], true));

        var updated = await fixture.Ownership.SetMcpAgentsAsync(
            Tenant, "hidden", [], OnlyAgentA, CancellationToken.None);

        Assert.Null(updated);
        Assert.Equal(["agent-b"], (await fixture.Mcp.GetAsync(Tenant, "hidden"))!.AgentIds);
    }

    [Fact]
    public async Task DeleteMcpAsync_WithInaccessibleOwner_Throws()
    {
        Fixture fixture = new();
        fixture.Mcp.Seed(Tenant, Server("shared", ["agent-a", "agent-b"], true));

        var error = await Assert.ThrowsAsync<ResourceOwnershipException>(() =>
            fixture.Ownership.DeleteMcpAsync(Tenant, "shared", OnlyAgentA, CancellationToken.None));
        Assert.True(error.Forbidden);
        Assert.NotNull(await fixture.Mcp.GetAsync(Tenant, "shared"));
    }

    [Fact]
    public async Task DeleteMcpAsync_OwnersAccessible_Deletes()
    {
        Fixture fixture = new();
        fixture.Mcp.Seed(Tenant, Server("shared", ["agent-a", "agent-b"], true));

        Assert.True(await fixture.Ownership.DeleteMcpAsync(Tenant, "shared", AllAgents, CancellationToken.None));
        Assert.Null(await fixture.Mcp.GetAsync(Tenant, "shared"));
    }

    [Fact]
    public async Task DeleteMcpAsync_InvisibleServer_ReturnsFalse()
    {
        Fixture fixture = new();
        fixture.Mcp.Seed(Tenant, Server("hidden", ["agent-b"], true));

        Assert.False(await fixture.Ownership.DeleteMcpAsync(Tenant, "hidden", OnlyAgentA, CancellationToken.None));
        Assert.NotNull(await fixture.Mcp.GetAsync(Tenant, "hidden"));
    }

    [Fact]
    public async Task ListSkillsAsync_ReportsEffectiveOwnersAndHidesInaccessibleSkills()
    {
        Fixture fixture = new();
        // 旧绑定可以写 Skill 的名称。
        fixture.Agents.Seed(Tenant, "agent-a", config => config.Skills.EnabledSkills = ["legacy-name"]);
        fixture.Skills.Seed(Skill("legacy", "legacy-name", null, null));
        fixture.Skills.Seed(Skill("generic", "Generic", [], true));
        fixture.Skills.Seed(Skill("hidden", "Hidden", ["agent-b"], true));

        IReadOnlyList<SkillInstanceConfig> listed = await fixture.Ownership.ListSkillsAsync(
            Tenant, OnlyAgentA, CancellationToken.None);

        Assert.Equal(["generic", "legacy"], listed.Select(skill => skill.Id));
        Assert.Equal(["agent-a"], listed[1].AgentIds);
    }

    [Fact]
    public async Task AddSkillAgentAsync_KeepsExistingOwners()
    {
        Fixture fixture = new();
        fixture.Skills.Seed(Skill("shared", "Shared", ["agent-a"], true));

        SkillInstanceConfig? updated = await fixture.Ownership.AddSkillAgentAsync(
            Tenant, "shared", "agent-a", OnlyAgentA, CancellationToken.None);

        Assert.Equal(["agent-a"], updated!.AgentIds);
    }

    [Fact]
    public async Task SetSkillAgentsAsync_UnassigningLastOwner_MakesSkillGeneric()
    {
        Fixture fixture = new();
        fixture.Skills.Seed(Skill("owned", "Owned", ["agent-a"], true));

        SkillInstanceConfig? updated = await fixture.Ownership.SetSkillAgentsAsync(
            Tenant, "owned", null, OnlyAgentA, CancellationToken.None);

        SkillInstanceConfig stored = (await fixture.Skills.GetAsync(Tenant, "owned"))!;
        Assert.Equal([], updated!.AgentIds);
        Assert.True(stored.IsClassified);
        Assert.True(AgentOwnership.IsAvailable(stored, "agent-a", legacyBound: true));
    }

    [Fact]
    public async Task RequireRemovableSkillAsync_WithInaccessibleOwner_Throws()
    {
        Fixture fixture = new();
        fixture.Skills.Seed(Skill("shared", "Shared", ["agent-b"], true));
        fixture.Skills.Seed(Skill("visible", "Visible", ["agent-a", "agent-b"], true));

        Assert.Null(await fixture.Ownership.RequireRemovableSkillAsync(Tenant, "shared", OnlyAgentA, CancellationToken.None));
        Assert.True((await Assert.ThrowsAsync<ResourceOwnershipException>(
            () => fixture.Ownership.RequireRemovableSkillAsync(Tenant, "visible", OnlyAgentA, CancellationToken.None))).Forbidden);
    }

    // 调用方只能看到 agent-a：可见的归属按请求替换，agent-b 的归属原样保留。
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Merge_RejectsGenericWhenHiddenBindingsRemain(bool empty)
    {
        var error = Assert.Throws<ResourceOwnershipException>(() =>
            OwnershipRules.Merge(empty ? [] : null, ["agent-a", "agent-b"], OnlyAgentA));
        Assert.True(error.Forbidden);
    }

    [Theory]
    [InlineData(new[] { "agent-a" }, new[] { "agent-a", "agent-b" }, new[] { "agent-a", "agent-b" })]
    [InlineData(null, new[] { "agent-a" }, new string[0])]
    public void Merge_ReplacesVisibleOwnersAndKeepsInaccessibleOnes(string[]? requested, string[] existing, string[]? expected)
    {
        Assert.Equal(expected, OwnershipRules.Merge(requested, existing, OnlyAgentA));
    }

    private static async Task<T> NotNull<T>(Task<T?> task) where T : class
    {
        T? value = await task;
        Assert.NotNull(value);
        return value;
    }

    private static McpServerConfig Server(string name, List<string>? agentIds, bool? isClassified) => new()
    {
        Name = name,
        Url = $"https://{name}.test",
        TenantId = Tenant,
        AgentIds = agentIds,
        IsClassified = isClassified
    };

    private static SkillInstanceConfig Skill(string id, string name, List<string>? agentIds, bool? isClassified) => new()
    {
        Id = id,
        Name = name,
        TenantId = Tenant,
        AgentIds = agentIds,
        IsClassified = isClassified
    };

    private sealed class Fixture
    {
        internal InMemoryAgentConfigRepository Agents { get; } = new();
        internal InMemoryMcpConfigRepository Mcp { get; } = new();
        internal InMemorySkillCatalogStore Skills { get; } = new();
        internal ResourceOwnership Ownership => new(Agents, Mcp, Skills);
    }
}
