using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public partial class ConfigurationEndpointTests
{
    [Fact]
    public async Task AgentSelection_OneSaveChangesOnlyTargetAndNeverRewritesResourceScope()
    {
        await using var host = await OwnershipHost.StartAsync();
        var instance = new RagInstanceConfig { Id = "kb", AgentIds = [], ApiKey = "v1.secret", AllowedRoles = ["staff"] };
        host.Agents.Seed("tenant-a", "source", config => config.Rag.Instances.Add(instance));
        host.Agents.Seed("tenant-a", "target");
        host.Skills.Seed(new() { TenantId = "tenant-a", Id = "lookup", Name = "lookup", AgentIds = ["source", "target"] });
        const string service = "/api/v1/admin/mcp/calendar";
        (await host.Client.PutAsJsonAsync(service, new McpServerConfig
            { Name = "calendar", Url = "https://example.test/calendar", AgentIds = [] })).EnsureSuccessStatusCode();

        host.Denied.Add("source");
        var row = Assert.Single((await host.Client.GetFromJsonAsync<JsonElement[]>(
            "/api/v1/admin/rag/instances?agentId=target"))!);
        Assert.Equal("", row.GetProperty("agentId").GetString());
        Assert.DoesNotContain("v1.secret", row.GetRawText());
        var key = row.GetProperty("selectionKey").GetString()!;
        Assert.Equal(instance.SelectionKey("source"), key);
        const string path = "/api/v1/admin/agents/target";
        var draft = (await host.Client.GetFromJsonAsync<AgentConfigEntity>(path))!;
        Assert.Null(draft.Config.Skills.SelectedSkillIds);
        draft.Config.Skills.SelectedSkillIds = ["lookup", "lookup"];
        draft.Config.Mcp.SelectedServerIds = ["calendar"];
        draft.Config.Rag.SelectedInstanceKeys = [key];
        draft.Description = "my changes";
        using var save = await host.Client.PutAsJsonAsync(path + "/config", draft);
        save.EnsureSuccessStatusCode();
        var updated = (await save.Content.ReadFromJsonAsync<AgentConfigEntity>())!;
        Assert.Equal("1", updated.CurrentVersion);
        Assert.Equal("my changes", updated.Description);
        Assert.Equal(["lookup"], updated.Config.Skills.SelectedSkillIds);
        Assert.Equal(["calendar"], updated.Config.Mcp.SelectedServerIds);
        Assert.Equal([key], updated.Config.Rag.SelectedInstanceKeys);
        Assert.Empty(updated.Config.Rag.Instances);
        using var stale = await host.Client.PutAsJsonAsync(path + "/config", draft);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        // An older client omits the new fields. An explicit empty list clears just the requested category.
        updated.Config.Skills.SelectedSkillIds = null;
        updated.Config.Mcp.SelectedServerIds = [];
        updated.Config.Rag.SelectedInstanceKeys = null;
        (await host.Client.PutAsJsonAsync(path + "/config", updated)).EnsureSuccessStatusCode();
        var saved = (await host.Client.GetFromJsonAsync<AgentConfigEntity>(path))!;
        Assert.Equal(["lookup"], saved.Config.Skills.SelectedSkillIds);
        Assert.Empty(saved.Config.Mcp.SelectedServerIds!);
        Assert.Equal([key], saved.Config.Rag.SelectedInstanceKeys);
        Assert.Empty((await host.Client.GetFromJsonAsync<McpServerConfig>(service))!.AgentIds!);
        var skill = (await host.Skills.GetAsync("tenant-a", "lookup"))!;
        Assert.Equal(["source", "target"], skill.AgentIds);
        Assert.Equal("1", skill.CurrentVersion);
        var source = (await host.Agents.GetAsync("tenant-a", "source"))!;
        Assert.Equal("0", source.CurrentVersion);
        var stored = Assert.Single(source.Config.Rag.Instances);
        Assert.Empty(stored.AgentIds!);
        Assert.Equal(["staff"], stored.AllowedRoles);
        Assert.Equal("v1.secret", stored.ApiKey);
    }

    [Fact]
    public async Task AgentSelection_NewAgentStartsEmptyAndLegacySelectionSurvivesBasicEdits()
    {
        await using var host = await OwnershipHost.StartAsync();
        const string path = "/api/v1/admin/agents/alpha";
        using var created = await host.Client.PutAsJsonAsync(path + "/config", new AgentConfigEntity { Name = "A" });
        created.EnsureSuccessStatusCode();
        var config = (await created.Content.ReadFromJsonAsync<AgentConfigEntity>())!.Config;
        Assert.Empty(config.Mcp.SelectedServerIds!);
        Assert.Empty(config.Skills.SelectedSkillIds!);
        Assert.Empty(config.Rag.SelectedInstanceKeys!);
        host.Agents.Seed("tenant-a", "old", c =>
        {
            c.Skills.EnabledSkills = ["legacy"];
            c.Mcp.EnabledServerIds = ["external"];
            c.Mcp.Servers.Add(new() { Name = "inline", Url = "https://example.test", TokenHeader = "X-Mcp", Token = "secret" });
            c.Rag.Instances.Add(new() { Id = "restricted", AgentIds = ["other"] });
            c.Rag.EnabledRagInstanceIds = ["kb", "restricted"];
            c.Rag.Enabled = true;
        });
        const string legacy = "/api/v1/admin/agents/old";
        var draft = (await host.Client.GetFromJsonAsync<AgentConfigEntity>(legacy))!;
        var server = Assert.Single(draft.Config.Mcp.Servers);
        Assert.Null(server.TokenHeader);
        Assert.Null(server.Token);
        Assert.Equal(["kb"], draft.Config.Rag.EnabledRagInstanceIds);
        Assert.Empty(draft.Config.Rag.Instances);
        draft.Config.Mcp.EnabledServerIds.Clear();
        draft.Config.Skills.EnabledSkills.Clear();
        draft.Config.Rag.EnabledRagInstanceIds.Clear();
        draft.Config.Rag.Enabled = false;
        (await host.Client.PutAsJsonAsync(legacy + "/config", draft)).EnsureSuccessStatusCode();
        var stored = (await host.Agents.GetAsync("tenant-a", "old"))!.Config;
        Assert.Equal(["legacy"], stored.Skills.EnabledSkills);
        Assert.Equal(["external"], stored.Mcp.EnabledServerIds);
        Assert.Equal("X-Mcp", Assert.Single(stored.Mcp.Servers).TokenHeader);
        Assert.Equal("secret", Assert.Single(stored.Mcp.Servers).Token);
        Assert.Equal(["kb", "restricted"], stored.Rag.EnabledRagInstanceIds);
        Assert.True(stored.Rag.Enabled);
        Assert.Null(stored.Skills.SelectedSkillIds);
        Assert.Null(stored.Mcp.SelectedServerIds);
        Assert.Null(stored.Rag.SelectedInstanceKeys);
    }

    [Theory]
    [InlineData("Skill")]
    [InlineData("MCP")]
    [InlineData("RAG")]
    public async Task AgentSelection_RevokedChoicesAreHiddenAndCannotBeResubmitted(string kind)
    {
        await using var host = await OwnershipHost.StartAsync();
        var instance = new RagInstanceConfig { Id = "kb", AgentIds = ["other"] };
        var key = instance.SelectionKey("other");
        host.Agents.Seed("tenant-a", "other", config => config.Rag.Instances.Add(instance));
        host.Agents.Seed("tenant-a", "target", config =>
        {
            config.Mcp.SelectedServerIds = ["private"];
            config.Skills.SelectedSkillIds = ["report"];
            config.Skills.Instances.Add(new() { TenantId = "tenant-a", Id = "report", Name = "report" });
            config.Rag.SelectedInstanceKeys = [key];
        });
        host.Skills.Seed(new() { TenantId = "tenant-a", Id = "report", Name = "report", AgentIds = ["other"] });
        (await host.Client.PutAsJsonAsync("/api/v1/admin/mcp/private",
            new McpServerConfig { Name = "private", Url = "https://example.test", AgentIds = ["other"] })).EnsureSuccessStatusCode();
        foreach (string list in new[] { "skills", "rag/instances", "mcp" })
        {
            string route = "/api/v1/admin/" + list + "?agentId=";
            Assert.Empty((await host.Client.GetFromJsonAsync<JsonElement[]>(route + "target"))!);
            Assert.Single((await host.Client.GetFromJsonAsync<JsonElement[]>(route + "other"))!);
            Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync(route + "missing")).StatusCode);
        }
        const string path = "/api/v1/admin/agents/target";
        var draft = (await host.Client.GetFromJsonAsync<AgentConfigEntity>(path))!;
        Assert.Empty(draft.Config.Mcp.SelectedServerIds!);
        Assert.Empty(draft.Config.Skills.SelectedSkillIds!);
        Assert.Empty(draft.Config.Skills.Instances);
        Assert.Empty(draft.Config.Rag.SelectedInstanceKeys!);
        if (kind == "Skill") draft.Config.Skills.SelectedSkillIds = ["report"];
        if (kind == "MCP") draft.Config.Mcp.SelectedServerIds = ["private"];
        if (kind == "RAG") draft.Config.Rag.SelectedInstanceKeys = [key];
        using var rejected = await host.Client.PutAsJsonAsync(path + "/config", draft);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal("0", (await host.Agents.GetAsync("tenant-a", "target"))!.CurrentVersion);
    }
}
