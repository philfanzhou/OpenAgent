using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;
using OpenAgent.Engine.Config;
using Xunit;

namespace OpenAgent.Engine.Tests.Config;

public sealed class RagScopeTests
{
    [Fact]
    public void ScopeIsIndependentOfStorageAndRevocationRemovesDiscoveryAndLookup()
    {
        var resource = new RagInstanceConfig { Id = "docs", AgentIds = ["b", "c"] };
        var source = new AgentConfigEntity { AgentId = "a" };
        source.Config.Rag.Instances.Add(resource);
        source.Config.Rag.EnabledRagInstanceIds.Add(resource.Id);
        RagConfig View(string id) => ConfigurationService.BuildRagView(id, new RagConfig(), [source]);

        Assert.Empty(View("a").Instances);
        Assert.Empty(View("a").EnabledRagInstanceIds);
        Assert.False(View("a").Enabled);
        Assert.True(View("b").Enabled);
        Assert.Single(View("c").Instances);
        resource.AgentIds = ["c"];
        Assert.Empty(View("b").Instances);
        Assert.False(View("b").Enabled);
        resource.AgentIds = [];
        Assert.True(View("a").Enabled);
        Assert.True(View("b").Enabled);
        resource.Enabled = false;
        Assert.False(View("b").Enabled);
        Assert.Empty(View("b").EnabledRagInstanceIds);
        Assert.Single(source.Config.Rag.Instances);
    }

    [Fact]
    public void LegacyInstanceStaysLocalUntilItsScopeIsSet()
    {
        var source = new AgentConfigEntity { AgentId = "a" };
        source.Config.Rag.Enabled = true;
        source.Config.Rag.Instances.Add(new RagInstanceConfig { Id = "local" });
        Assert.Single(ConfigurationService.BuildRagView("a", new(), [source]).Instances);
        Assert.Empty(ConfigurationService.BuildRagView("b", new(), [source]).Instances);
    }
}
