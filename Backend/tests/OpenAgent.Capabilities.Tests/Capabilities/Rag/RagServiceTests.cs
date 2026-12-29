using Moq;
using OpenAgent.Capabilities.Rag;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;
using OpenAgent.Contracts.Security;
using Xunit;

namespace OpenAgent.Capabilities.Tests.Capabilities;

public sealed class RagServiceTests
{
    [Theory]
    [InlineData("alice", "alice", true)]
    [InlineData("alice", "bob", false)]
    [InlineData("alice", "oa1_partition", false)]
    [InlineData(null, "alice", false)]
    [InlineData(null, "oa1_partition", true)]
    public async Task PersonalAclUsesResolvedSsoSubjectWithoutChangingStorageOwner(
        string? subject, string allowedUser, bool allowed)
    {
        var instance = new RagInstanceConfig
        {
            Id = "docs", ApiEndpoint = "https://rag.example", AllowedUserIds = [allowedUser]
        };
        var config = new RagConfig { Enabled = true, Instances = [instance] };
        var adapter = new Mock<IRagAdapter>();
        var service = new RagService(Mock.Of<IHttpClientFactory>(), Mock.Of<IRagRegistry>(), [adapter.Object]);
        var user = new AgentUserContext
        {
            UserId = "oa1_partition", TenantId = "tenant",
            SsoIdentity = subject == null ? null : new SsoIdentity("issuer", subject),
            Claims = new Dictionary<string, string> { ["oa.subject"] = "alice" }
        };
        await service.SearchAsync("query", 1, config, user);
        adapter.Verify(a => a.CanHandle(instance), allowed ? Times.Once() : Times.Never());
        Dictionary<string, object> metadata = [];
        await service.IndexDocumentAsync("content", metadata, "docs", config, user);
        adapter.Verify(a => a.CanHandle(instance), Times.Exactly(allowed ? 2 : 0));
        if (allowed)
            Assert.Equal("oa1_partition", metadata["indexed_by"]);
        else
            Assert.Empty(metadata);
    }

    [Fact]
    public async Task ExplicitSelection_NeverFallsBackToRegistryForSearchOrIndex()
    {
        var instance = new RagInstanceConfig { Id = "docs", ApiEndpoint = "https://rag.example" };
        var registry = new Mock<IRagRegistry>();
        registry.Setup(r => r.GetAllInstances()).Returns([instance]);
        var adapter = new Mock<IRagAdapter>();
        var service = new RagService(Mock.Of<IHttpClientFactory>(), registry.Object, [adapter.Object]);
        var config = new RagConfig
        {
            Enabled = true, EnabledRagInstanceIds = ["docs"], SelectedInstanceKeys = [], Instances = [instance]
        };
        var user = new AgentUserContext { UserId = "reader", TenantId = "tenant" };
        async Task InvokeAsync()
        {
            await service.SearchAsync("query", 1, config, user);
            await service.IndexDocumentAsync("content", null, "docs", config, user);
        }

        await InvokeAsync();
        config.Instances.Clear();
        await InvokeAsync();
        config.SelectedInstanceKeys = [instance.SelectionKey("other")];
        await InvokeAsync();
        registry.Verify(r => r.GetAllInstances(), Times.Never);
        adapter.Verify(a => a.CanHandle(It.IsAny<RagInstanceConfig>()), Times.Never);

        config.SelectedInstanceKeys = null;
        await InvokeAsync();
        registry.Verify(r => r.GetAllInstances(), Times.Exactly(2));
        adapter.Verify(a => a.CanHandle(instance), Times.Exactly(2));
    }
}
