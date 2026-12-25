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

    [Fact]
    public void BuildRagView_ExplicitEmptySelection_DisablesLegacyAndSharedInstances()
    {
        var local = new RagConfig { Enabled = true, EnabledRagInstanceIds = ["registry"] };
        var legacy = ConfigurationService.BuildRagView("a", local, []);
        Assert.True(legacy.Enabled);
        Assert.Null(legacy.SelectedInstanceKeys);
        Assert.Equal(["registry"], legacy.EnabledRagInstanceIds);

        var source = new AgentConfigEntity { AgentId = "other" };
        source.Config.Rag.Instances.Add(new() { Id = "shared", AgentIds = [] });
        local.Instances.Add(new() { Id = "local" });
        local.SelectedInstanceKeys = [];
        var view = ConfigurationService.BuildRagView("a", local, [source]);
        Assert.False(view.Enabled);
        Assert.Empty(view.SelectedInstanceKeys!);
        Assert.Empty(view.EnabledRagInstanceIds);
        Assert.Empty(view.Instances);
        Assert.Single(local.Instances);
    }

    [Fact]
    public void BuildRagView_SelectionDoesNotOverrideScopeOrEnableDisabledResources()
    {
        var legacy = new RagInstanceConfig { Id = "local" };
        var bound = new RagInstanceConfig { Id = "bound", AgentIds = ["a"], AllowedRoles = ["support"] };
        var disabled = new RagInstanceConfig { Id = "disabled", AgentIds = [], Enabled = false };
        var source = new AgentConfigEntity { AgentId = "other" };
        source.Config.Rag.Instances = [bound, disabled, new() { Id = "unselected", AgentIds = [] }];
        var local = new RagConfig
        {
            Instances = [legacy],
            SelectedInstanceKeys = [legacy.SelectionKey("a"), bound.SelectionKey("other"), disabled.SelectionKey("other")]
        };
        RagConfig View() => ConfigurationService.BuildRagView("a", local, [source]);

        var view = View();
        Assert.True(view.Enabled);
        Assert.Equal(["bound"], view.EnabledRagInstanceIds);
        Assert.Equal(["support"], Assert.Single(view.Instances).AllowedRoles);
        bound.AgentIds = ["b"];
        Assert.False(View().Enabled);
        Assert.Empty(View().Instances);
        local.Enabled = true;
        Assert.Equal("local", Assert.Single(View().Instances).Id);
        Assert.Equal(3, local.SelectedInstanceKeys.Count);
    }

    [Fact]
    public void BuildRagView_SameIdInDifferentSources_FiltersBySourceBeforeDeduplication()
    {
        var first = new RagInstanceConfig { Id = "docs", Name = "local", AgentIds = [] };
        var second = new RagInstanceConfig { Id = "DOCS", Name = "external", AgentIds = [] };
        var local = new RagConfig { Instances = [first] };
        var source = new AgentConfigEntity { AgentId = "other" };
        source.Config.Rag.Instances = [second, second.Copy()];
        RagConfig View() => ConfigurationService.BuildRagView("a", local, [source]);

        Assert.Equal("local", Assert.Single(View().Instances).Name);
        local.SelectedInstanceKeys = [second.SelectionKey("other")];
        Assert.Equal("external", Assert.Single(View().Instances).Name);
        local.SelectedInstanceKeys.Add(first.SelectionKey("a"));
        Assert.Equal(["local", "external"], View().Instances.Select(item => item.Name));
        local.SelectedInstanceKeys = [second.SelectionKey("other")];
        source.Config.Rag.Instances.Clear();
        Assert.Empty(View().Instances);
    }
}
