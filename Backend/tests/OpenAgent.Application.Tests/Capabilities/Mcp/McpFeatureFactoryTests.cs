using Moq;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;
using OpenAgent.Application.Capabilities.Mcp;
using OpenAgent.Application.Tooling.Abstractions;
using OpenAgent.Contracts.Requests;
using OpenAgent.Capabilities.Security;
using Xunit;

namespace OpenAgent.Application.Tests.Capabilities;

public sealed class McpFeatureFactoryTests
{
    private const string AgentId = "agent-1";
    private static readonly AgentUserContext User = new() { UserId = "user-1", TenantId = "tenant-1" };

    [Fact]
    public async Task CreateAsync_ResolvesTenantTokenOnlyForRuntime()
    {
        var repository = new StubRepository(new McpServerConfig
        {
            Name = "orders", Url = "https://orders.test/mcp", TenantId = "tenant-1", AgentIds = [],
            TokenHeader = "X-API-Key", Token = "v1.protected"
        });
        var secrets = new Mock<IAgentSecretResolver>(MockBehavior.Strict);
        secrets.Setup(item => item.ResolveAsync("tenant-1", "v1.protected", It.IsAny<CancellationToken>()))
            .ReturnsAsync("test-token");
        var factory = new McpFeatureFactory(new AllowAllAgentAuthorizationService(),
            repository, secrets: secrets.Object);
        var feature = await factory.CreateAsync(AgentId, new AgentConfig(), User, default);
        var server = Assert.Single(feature.McpServers);
        Assert.Equal("test-token", server.Credential!.Value);
        Assert.DoesNotContain("test-token", System.Text.Json.JsonSerializer.Serialize(server));
        Assert.DoesNotContain("test-token", server.ToString());
    }

    [Fact]
    public async Task CreateAsync_InlineServers_ResolveToDefinitions()
    {
        McpFeatureFactory factory = CreateFactory(new AllowAllAgentAuthorizationService());

        AgentFeature feature = await factory.CreateAsync(AgentId, new AgentConfig
        {
            Mcp = new McpConfig
            {
                Servers =
                [
                    new McpServerConfig { Name = "localmcp", Url = "http://127.0.0.1:9/mcp", Type = McpServerType.Http, TenantId = "tenant-1" },
                    new McpServerConfig { Name = "events", Url = "http://127.0.0.1:9/sse", Type = McpServerType.SSE, TenantId = "tenant-1" }
                ]
            }
        }, User, CancellationToken.None);

        Assert.Empty(feature.Tools);
        (string, string, string)[] mapped = feature.McpServers
            .Select(server => (server.Name, server.Url, server.Type))
            .ToArray();
        Assert.Equal(("localmcp", "http://127.0.0.1:9/mcp", "http"), mapped[0]);
        Assert.Equal(("events", "http://127.0.0.1:9/sse", "sse"), mapped[1]);
        Assert.Equal(2, mapped.Length);
    }

    [Fact]
    public async Task CreateAsync_EnabledServerIds_ResolveThroughRepositoryAndDeduplicate()
    {
        var repository = new StubRepository(new McpServerConfig
        {
            Name = "published", Url = "http://published.test/mcp", Type = McpServerType.Http, TenantId = "tenant-1"
        });
        McpFeatureFactory factory = CreateFactory(new AllowAllAgentAuthorizationService(), repository);

        AgentFeature feature = await factory.CreateAsync(AgentId, new AgentConfig
        {
            Mcp = new McpConfig
            {
                EnabledServerIds = ["published", "published"],
                Servers = [new McpServerConfig { Name = "inline-ignored", Url = "http://inline.test" }]
            }
        }, User, CancellationToken.None);

        // EnabledServerIds 优先于内联 Servers；重复引用只透传一次。
        var server = Assert.Single(feature.McpServers);
        Assert.Equal("published", server.Name);
        Assert.Equal("http://published.test/mcp", server.Url);
    }

    [Fact]
    public async Task CreateAsync_UnknownServerId_IsSkipped()
    {
        McpFeatureFactory factory = CreateFactory(
            new AllowAllAgentAuthorizationService(), new StubRepository());

        AgentFeature feature = await factory.CreateAsync(AgentId, new AgentConfig
        {
            Mcp = new McpConfig
            {
                EnabledServerIds = ["missing"],
                Servers = [new McpServerConfig { Name = "inline", Url = "http://inline.test", TenantId = "tenant-1" }]
            }
        }, User, CancellationToken.None);

        // 注册表里不存在的 id 不报错；EnabledServerIds 仍优先于内联配置。
        Assert.Empty(feature.McpServers);
    }

    [Fact]
    public async Task CreateAsync_GenericAndOwnedServers_NeedNoLegacyBinding()
    {
        var repository = new StubRepository(
            Server("generic", []),
            Server("owned", [AgentId]),
            Server("foreign", ["agent-2"]),
            Server("unassigned", null));
        McpFeatureFactory factory = CreateFactory(new AllowAllAgentAuthorizationService(), repository);

        AgentFeature feature = await factory.CreateAsync(AgentId, new AgentConfig(), User, CancellationToken.None);

        Assert.Equal(["generic", "owned"], feature.McpServers.Select(server => server.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task CreateAsync_DifferentOwnersWithCaseVariants_DoNotMaskTheAvailableService()
    {
        var repository = new StubRepository(Server("Docs", ["other"]), Server("docs", [AgentId]));
        var factory = CreateFactory(new AllowAllAgentAuthorizationService(), repository);
        var feature = await factory.CreateAsync(AgentId, new AgentConfig(), User, default);
        Assert.Equal("docs", Assert.Single(feature.McpServers).Name);
    }

    [Fact]
    public async Task CreateAsync_LegacyDirectory_OnlyUnboundResourcesBecomeGeneric()
    {
        var agents = new Moq.Mock<IAgentConfigRepository>();
        agents.Setup(a => a.ListAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<CancellationToken>()))
            .ReturnsAsync([new OpenAgent.Contracts.Models.AgentConfigEntity
            {
                AgentId = "other",
                Config = new AgentConfig { Mcp = new() { EnabledServerIds = ["legacy"] }, Skills = new() { EnabledSkills = ["legacy"] } }
            }]);
        var repository = new StubRepository(Server("free", null), Server("legacy", null));
        var factory = new McpFeatureFactory(new AllowAllAgentAuthorizationService(), repository, agents.Object);
        var feature = await factory.CreateAsync(AgentId, new AgentConfig(), User, CancellationToken.None);
        Assert.Equal("free", Assert.Single(feature.McpServers).Name);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateAsync_UnclassifiedServer_FollowsLegacyBinding(bool legacyBound)
    {
        // 未归类的 server 保持升级前的行为：只对旧绑定列表里点名的 Agent 可用。
        var repository = new StubRepository(Server("legacy", null));
        McpFeatureFactory factory = CreateFactory(new AllowAllAgentAuthorizationService(), repository);
        AgentConfig config = new() { Mcp = new McpConfig { EnabledServerIds = legacyBound ? ["legacy"] : [] } };

        AgentFeature feature = await factory.CreateAsync(AgentId, config, User, CancellationToken.None);

        Assert.Equal(legacyBound, feature.McpServers.Count == 1);
    }

    [Fact]
    public async Task CreateAsync_ReclassifiedServer_IgnoresLegacyBinding()
    {
        // 归属改为其他 Agent 之后，旧绑定列表不再让 server 对本 Agent 可用。
        var repository = new StubRepository(Server("moved", ["agent-2"]));
        McpFeatureFactory factory = CreateFactory(new AllowAllAgentAuthorizationService(), repository);
        AgentConfig config = new() { Mcp = new McpConfig { EnabledServerIds = ["moved"] } };

        AgentFeature feature = await factory.CreateAsync(AgentId, config, User, CancellationToken.None);

        Assert.Empty(feature.McpServers);
    }

    [Fact]
    public async Task CreateAsync_NoLegacyIds_IncludesInlineServersAlongsideCatalog()
    {
        var repository = new StubRepository(Server("generic", []));
        McpFeatureFactory factory = CreateFactory(new AllowAllAgentAuthorizationService(), repository);
        AgentConfig config = new()
        {
            Mcp = new McpConfig { Servers = [Server("inline", null)] }
        };

        AgentFeature feature = await factory.CreateAsync(AgentId, config, User, CancellationToken.None);

        Assert.Equal(["generic", "inline"], feature.McpServers.Select(server => server.Name));
    }

    [Fact]
    public async Task CreateAsync_ExplicitAndLegacySharedServersOnlyReachListedAgentsAndInlineCopiesCannotOverrideThem()
    {
        var agents = new Mock<IAgentConfigRepository>();
        agents.Setup(a => a.ListAsync("tenant-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { AgentId, "other" }.Select(id => new OpenAgent.Contracts.Models.AgentConfigEntity
            {
                AgentId = id, Config = new AgentConfig { Mcp = new() { EnabledServerIds = ["legacy"] } }
            }).ToArray());
        var repository = new StubRepository(Server("private", ["other"]),
            Server("shared", [AgentId, "other"]), Server("legacy", null));
        var factory = new McpFeatureFactory(new AllowAllAgentAuthorizationService(), repository, agents.Object);
        AgentConfig config = new()
        {
            Mcp = new()
            {
                Servers = [Server("PRIVATE", null), Server("SHARED", null), Server("LEGACY", null),
                    Server("restricted", ["other"]), Server("standalone", null)]
            }
        };

        var first = await factory.CreateAsync(AgentId, config, User, default);
        var second = await factory.CreateAsync("other", new AgentConfig(), User, default);
        var outsider = await factory.CreateAsync("outsider", config, User, default);

        Assert.Equal(["shared", "legacy", "standalone"], first.McpServers.Select(item => item.Name));
        Assert.Equal(["private", "shared", "legacy"], second.McpServers.Select(item => item.Name));
        Assert.Equal("standalone", Assert.Single(outsider.McpServers).Name);
    }

    [Fact]
    public async Task CreateAsync_ExplicitSelectionLimitsAvailableServersWithoutChangingLegacyOwnership()
    {
        var foreign = Server("foreign", []);
        foreign.TenantId = "other";
        var skipped = Server("skipped", []);
        skipped.TokenHeader = "Authorization";
        var repository = new StubRepository(Server("generic", []), Server("shared", [AgentId, "other"]),
            Server("private", ["other"]), Server("legacy", null), Server("unbound", null), foreign, skipped);
        var config = new AgentConfig
        {
            Mcp = new()
            {
                EnabledServerIds = ["legacy"],
                SelectedServerIds = ["GENERIC", "generic", "shared", "private", "unbound", "standalone", "restricted", "foreign"],
                Servers = [Server("PRIVATE", null), Server("standalone", null), Server("restricted", ["other"]), foreign]
            }
        };
        var factory = CreateFactory(new AllowAllAgentAuthorizationService(), repository);
        var feature = await factory.CreateAsync(AgentId, config, User, default);
        Assert.Equal(["generic", "shared", "standalone"], feature.McpServers.Select(server => server.Name));
        Assert.Equal(["legacy"], config.Mcp.EnabledServerIds);

        config.Mcp.SelectedServerIds = ["LEGACY"];
        Assert.Equal("legacy", Assert.Single((await factory.CreateAsync(AgentId, config, User, default)).McpServers).Name);
        config.Mcp.SelectedServerIds = [];
        Assert.Empty((await factory.CreateAsync(AgentId, config, User, default)).McpServers);
    }

    [Fact]
    public async Task CreateAsync_SelectedMcpStillRequiresCallersAuthorization()
    {
        var factory = CreateFactory(new DenyMcpAuthorizationService(), new StubRepository(Server("generic", [])));
        var config = new AgentConfig
        {
            Mcp = new() { SelectedServerIds = ["generic", "local"], Servers = [Server("local", null)] }
        };
        Assert.Empty((await factory.CreateAsync(AgentId, config, User, default)).McpServers);
    }

    private static McpServerConfig Server(string name, List<string>? agentIds) => new()
    {
        Name = name,
        Url = $"https://{name}.test/mcp",
        TenantId = "tenant-1",
        AgentIds = agentIds
    };

    [Fact]
    public async Task CreateAsync_DifferentTenantServer_IsNotExposed()
    {
        McpFeatureFactory factory = CreateFactory(new AllowAllAgentAuthorizationService());

        AgentFeature feature = await factory.CreateAsync(AgentId, new AgentConfig
        {
            Mcp = new McpConfig
            {
                Servers = [new McpServerConfig { Name = "foreign", Url = "http://foreign.test", TenantId = "tenant-2" }]
            }
        }, User, CancellationToken.None);

        Assert.Empty(feature.McpServers);
    }

    [Fact]
    public async Task CreateAsync_UnauthorizedServer_IsNotExposed()
    {
        McpFeatureFactory factory = CreateFactory(new DenyMcpAuthorizationService());

        AgentFeature feature = await factory.CreateAsync(AgentId, new AgentConfig
        {
            Mcp = new McpConfig
            {
                Servers = [new McpServerConfig { Name = "secret", Url = "http://secret.test", TenantId = "tenant-1" }]
            }
        }, User, CancellationToken.None);

        Assert.Empty(feature.McpServers);
    }

    private static McpFeatureFactory CreateFactory(
        IAgentAuthorizationService authorization,
        IMcpConfigRepository? repository = null) =>
        new(authorization, repository);

    private sealed class StubRepository(params McpServerConfig[] servers) : IMcpConfigRepository
    {
        private readonly List<McpServerConfig> _servers = [.. servers];

        public Task<McpServerConfig?> GetAsync(string tenantId, string id, CancellationToken cancellationToken = default) =>
            Task.FromResult(_servers.FirstOrDefault(server =>
                string.Equals(server.Name, id, StringComparison.OrdinalIgnoreCase)));

        public Task<IReadOnlyList<McpServerConfig>> ListAsync(string tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<McpServerConfig>>(_servers);

        public Task<bool> SaveAsync(string tenantId, McpServerConfig server, McpServerConfig? expected, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> DeleteAsync(string tenantId, McpServerConfig expected, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class DenyMcpAuthorizationService : IAgentAuthorizationService
    {
        public Task<bool> IsAuthorizedAsync(
            AgentAuthorizationRequest request,
            IAgentUserContext user,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(request.ResourceType != AgentResourceType.Mcp);

        public Task EnsureAuthorizedAsync(
            AgentAuthorizationRequest request,
            IAgentUserContext user,
            CancellationToken cancellationToken = default) =>
            throw new AgentException(AgentErrorCode.PermissionDenied, "denied");

        public Task<bool> IsAvailableAsync(
            AgentAuthorizationRequest request,
            IAgentUserContext user,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(request.ResourceType != AgentResourceType.Mcp);
    }
}
