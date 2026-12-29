using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;
using OpenAgent.Capabilities.Security;
using Xunit;

namespace OpenAgent.Capabilities.Tests.Security;

public class AgentAuthorizationExtensionsTests
{
    [Theory]
    [InlineData(true, "t1", false, "", true)]
    [InlineData(false, "t1", false, "", false)]
    [InlineData(true, null, false, "", false)]
    [InlineData(true, "t1", true, "", false)]
    [InlineData(true, "t1", true, "model.invoke", true)]
    public async Task Platform_ModelUseRequiresTenantAndAuthenticationAndPreservesApiKeyScopes(
        bool authenticated, string? tenant, bool apiKey, string scope, bool allowed)
    {
        var roles = new Moq.Mock<IRoleAccessStore>(Moq.MockBehavior.Strict);
        var gate = new PlatformAgentAuthorizationService(roles.Object);
        AgentUserContext user = new()
        {
            UserId = "u1", TenantId = tenant, IsAuthenticated = authenticated, IsApiKey = apiKey,
            Claims = new Dictionary<string, string> { ["scope"] = scope }
        };
        Assert.Equal(allowed, await gate.IsAuthorizedAsync(new("a1", AgentResourceType.Model, "m1", "invoke"), user, default));
        roles.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScopedAccess_ModelGrantDoesNotAuthorizeTools(bool delegated)
    {
        var roles = new Moq.Mock<IRoleAccessStore>(Moq.MockBehavior.Strict);
        var service = new PlatformAgentAuthorizationService(roles.Object);
        AgentUserContext user = new()
        {
            UserId = "caller", TenantId = "t1",
            Claims = delegated
                ? new Dictionary<string, string> { ["oa.actor"] = "partner", ["scope"] = "model.invoke" }
                : new Dictionary<string, string> { ["oa.direct_scope"] = "model.invoke" }
        };
        Assert.True(await service.IsAuthorizedAsync(new("a1", AgentResourceType.Model, "m", "invoke"), user));
        Assert.False(await service.IsAuthorizedAsync(new("a1", AgentResourceType.Tool, "t", "invoke"), user));
        roles.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("agent.execute", false, true)]
    [InlineData("agent.execute", true, false)]
    [InlineData("agent.admin", true, false)]
    [InlineData("model.invoke", false, false)]
    public async Task ApiKey_RequiresBothGrantAndAgentAccess(string grants, bool restricted, bool expected)
    {
        var roles = new Moq.Mock<IRoleAccessStore>(Moq.MockBehavior.Strict);
        roles.Setup(r => r.FindDeniedAgentsAsync("t1", null, Moq.It.IsAny<string[]>(), default))
            .Returns(Task.FromResult<IReadOnlyList<string>>(restricted ? ["a1"] : []));
        var service = new PlatformAgentAuthorizationService(roles.Object);
        AgentUserContext key = new()
        {
            UserId = "client", TenantId = "t1", IsApiKey = true,
            Claims = new Dictionary<string, string> { ["scope"] = grants }
        };
        Assert.Equal(expected, await service.IsAuthorizedAsync(
            new("a1", AgentResourceType.Agent, "a1", "execute"), key, default));
    }

    [Theory]
    [InlineData("scope", "  agent.execute  ", true)]
    [InlineData("scope", "AGENT.EXECUTE", true)]
    [InlineData("scope", "agent.admin", true)]
    [InlineData("scope", "model.invoke", false)]
    [InlineData("scp", "tool.use agent.execute", true)]
    [InlineData("permissions", "\tagent.execute \nmodel.invoke ", true)]
    [InlineData("oa.direct_scope", "agent.execute", true)]
    [InlineData("other", "agent.execute", false)]
    public async Task ScopedAccess_MatchesSpaceSeparatedGrantsIgnoringCase(
        string claimKey, string grants, bool expected)
    {
        var roles = new Moq.Mock<IRoleAccessStore>(Moq.MockBehavior.Strict);
        if (expected)
        {
            roles.Setup(r => r.FindDeniedAgentsAsync("t1", null, Moq.It.IsAny<string[]>(), default))
                .Returns(Task.FromResult<IReadOnlyList<string>>([]));
        }
        var service = new PlatformAgentAuthorizationService(roles.Object);
        AgentUserContext user = new()
        {
            UserId = "caller", TenantId = "t1", IsApiKey = true,
            Claims = new Dictionary<string, string> { [claimKey] = grants }
        };
        Assert.Equal(expected, await service.IsAuthorizedAsync(
            new("a1", AgentResourceType.Agent, "a1", "execute"), user));
        if (!expected)
        {
            roles.VerifyNoOtherCalls();
        }
    }

    [Fact]
    public async Task ApiKey_AdminRoleBypassesScopeList()
    {
        var roles = new Moq.Mock<IRoleAccessStore>(Moq.MockBehavior.Strict);
        roles.Setup(r => r.FindDeniedAgentsAsync("t1", null, Moq.It.IsAny<string[]>(), default))
            .Returns(Task.FromResult<IReadOnlyList<string>>([]));
        var service = new PlatformAgentAuthorizationService(roles.Object);
        AgentUserContext key = new()
        {
            UserId = "client", TenantId = "t1", IsApiKey = true,
            Roles = ["ADMIN"],
            Claims = new Dictionary<string, string> { ["scope"] = "" }
        };
        Assert.True(await service.IsAuthorizedAsync(new("a1", AgentResourceType.Agent, "a1", "execute"), key));
    }

    [Theory]
    [InlineData(AgentResourceType.Mcp, "use", "mcp.use", true)]
    [InlineData(AgentResourceType.Skill, "use", "skill.use", true)]
    [InlineData(AgentResourceType.Tool, "invoke", "tool.invoke", true)]
    [InlineData(AgentResourceType.Function, "invoke", "agent.invoke", true)]
    [InlineData(AgentResourceType.Tool, "use", "Agent.Use", true)]
    [InlineData(AgentResourceType.Mcp, "use", "model.use", false)]
    public async Task ScopedAccess_MatchesResourceAndAgentFallbackGrants(
        AgentResourceType resourceType, string action, string grants, bool expected)
    {
        var roles = new Moq.Mock<IRoleAccessStore>(Moq.MockBehavior.Strict);
        if (expected)
        {
            roles.Setup(r => r.FindDeniedAgentsAsync("t1", null, Moq.It.IsAny<string[]>(), default))
                .Returns(Task.FromResult<IReadOnlyList<string>>([]));
        }
        var service = new PlatformAgentAuthorizationService(roles.Object);
        AgentUserContext user = new()
        {
            UserId = "caller", TenantId = "t1", IsApiKey = true,
            Claims = new Dictionary<string, string> { ["scope"] = grants }
        };
        Assert.Equal(expected, await service.IsAuthorizedAsync(
            new("a1", resourceType, "r1", action), user));
        if (!expected)
        {
            roles.VerifyNoOtherCalls();
        }
    }

    [Fact]
    public async Task ScopedAccess_CombinesMultipleScopeClaimsAndIgnoresOtherKeys()
    {
        var roles = new Moq.Mock<IRoleAccessStore>(Moq.MockBehavior.Strict);
        roles.Setup(r => r.FindDeniedAgentsAsync("t1", null, Moq.It.IsAny<string[]>(), default))
            .Returns(Task.FromResult<IReadOnlyList<string>>([]));
        var service = new PlatformAgentAuthorizationService(roles.Object);
        AgentUserContext user = new()
        {
            UserId = "caller", TenantId = "t1", IsApiKey = true,
            Claims = new Dictionary<string, string>
            {
                ["scope"] = "model.invoke",
                ["other"] = "agent.execute",
                ["scp"] = "agent.execute",
                ["permissions"] = "   "
            }
        };
        Assert.True(await service.IsAuthorizedAsync(
            new("a1", AgentResourceType.Agent, "a1", "execute"), user));
        roles.Verify(r => r.FindDeniedAgentsAsync("t1", null, Moq.It.IsAny<string[]>(), default), Moq.Times.Once());
    }

    [Fact]
    public async Task ScopedAccess_NonApiKeyIgnoresAdminRoleBypass()
    {
        var roles = new Moq.Mock<IRoleAccessStore>(Moq.MockBehavior.Strict);
        var service = new PlatformAgentAuthorizationService(roles.Object);
        AgentUserContext user = new()
        {
            UserId = "caller", TenantId = "t1",
            Roles = ["Admin"],
            Claims = new Dictionary<string, string> { ["oa.direct_scope"] = "model.invoke" }
        };
        Assert.False(await service.IsAuthorizedAsync(
            new("a1", AgentResourceType.Agent, "a1", "execute"), user));
        roles.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ScopedAccess_NullClaimValueStillThrowsNullReference()
    {
        var roles = new Moq.Mock<IRoleAccessStore>(Moq.MockBehavior.Strict);
        roles.Setup(r => r.FindDeniedAgentsAsync("t1", null, Moq.It.IsAny<string[]>(), default))
            .Returns(Task.FromResult<IReadOnlyList<string>>([]));
        var service = new PlatformAgentAuthorizationService(roles.Object);
        AgentUserContext user = new()
        {
            UserId = "caller", TenantId = "t1", IsApiKey = true,
            Claims = new Dictionary<string, string> { ["scope"] = "agent.execute", ["scp"] = null! }
        };
        await Assert.ThrowsAsync<NullReferenceException>(() => service.IsAuthorizedAsync(
            new("a1", AgentResourceType.Agent, "a1", "execute"), user));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedLookupIsNotReused(bool canceled)
    {
        var roles = new Moq.Mock<IRoleAccessStore>(Moq.MockBehavior.Strict);
        var first = canceled
            ? Task.FromCanceled<IReadOnlyList<string>>(new CancellationToken(true))
            : Task.FromException<IReadOnlyList<string>>(new IOException("database offline"));
        roles.SetupSequence(r => r.FindDeniedAgentsAsync("t1", null, Moq.It.IsAny<string[]>(), Moq.It.IsAny<CancellationToken>()))
            .Returns(first).Returns(Task.FromResult<IReadOnlyList<string>>([]));
        var service = new PlatformAgentAuthorizationService(roles.Object);
        Task Check() => service.EnsureAgentAuthorizedAsync("a1", Context(), default);
        if (canceled) await Assert.ThrowsAnyAsync<OperationCanceledException>(Check);
        else await Assert.ThrowsAsync<IOException>(Check);
        await Check();
        await Check();
        roles.Verify(r => r.FindDeniedAgentsAsync("t1", null, Moq.It.IsAny<string[]>(), Moq.It.IsAny<CancellationToken>()), Moq.Times.Exactly(2));
    }

    [Fact]
    public async Task EnsureAgentAuthorizedAsync_Deny_ThrowsAgentException()
    {
        var gate = new DenyAllAuthorizationService();

        await Assert.ThrowsAsync<AgentException>(
            () => gate.EnsureAgentAuthorizedAsync("a1", Context(), default));
    }

    [Fact]
    public async Task EnsureModelAuthorizedAsync_UsesSelectedProfileAndModel()
    {
        var authorization = new RecordingAuthorizationService();

        await authorization.EnsureModelAuthorizedAsync(
            "a1",
            new LlmConfig { Provider = "profile-1", ModelId = "model-1" },
            Context(),
            default);

        Assert.Equal(AgentResourceType.Model, authorization.Request?.ResourceType);
        Assert.Equal("profile-1/model-1", authorization.Request?.ResourceId);
    }

    private static AgentUserContext Context() => new() { UserId = "u1", TenantId = "t1" };

    private sealed class DenyAllAuthorizationService : IAgentAuthorizationService
    {
        public Task<bool> IsAuthorizedAsync(
            AgentAuthorizationRequest request,
            IAgentUserContext userContext,
            CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class RecordingAuthorizationService : IAgentAuthorizationService
    {
        internal AgentAuthorizationRequest? Request { get; private set; }

        public Task<bool> IsAuthorizedAsync(
            AgentAuthorizationRequest request,
            IAgentUserContext userContext,
            CancellationToken cancellationToken = default)
        {
            Request = request;
            return Task.FromResult(true);
        }
    }
}
