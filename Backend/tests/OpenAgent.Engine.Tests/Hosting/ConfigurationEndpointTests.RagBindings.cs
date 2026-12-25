using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using OpenAgent.Contracts.Configuration;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public partial class ConfigurationEndpointTests
{
    [Fact]
    public async Task RagBindings_UseSourceVersionAndPreserveSettingsAndSecrets()
    {
        await using var host = await OwnershipHost.StartAsync();
        host.Agents.Seed("tenant-a", "source", config => config.Rag.Instances.Add(new RagInstanceConfig
        {
            Id = "kb", ApiKey = "v1.secret", AllowedRoles = ["support"], Enabled = true, CollectionName = "docs"
        }));
        host.Agents.Seed("tenant-a", "target");
        const string path = "/api/v1/admin/rag/kb/agents?agentId=source";
        var rows = await host.Client.GetFromJsonAsync<JsonElement[]>("/api/v1/admin/rag/instances");
        var sourceVersion = Assert.Single(rows!).GetProperty("sourceVersion").GetString();
        using var saved = await host.Client.PutAsJsonAsync(path,
            new { sourceVersion, agentIds = new[] { "target", "source" }, enabled = true, apiKey = "other" });
        saved.EnsureSuccessStatusCode();
        var response = await saved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.DoesNotContain("v1.secret", response.GetRawText());
        Assert.Equal("1", response.GetProperty("sourceVersion").GetString());
        var instance = response.GetProperty("instance").Deserialize<RagInstanceConfig>(JsonSerializerOptions.Web)!;
        Assert.Equal(["source", "target"], instance.AgentIds);
        Assert.False(instance.Enabled);
        Assert.Equal("docs", instance.CollectionName);
        using var stale = await host.Client.PutAsJsonAsync(path, new { sourceVersion, agentIds = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var stored = (await host.Agents.GetAsync("tenant-a", "source"))!;
        var rag = Assert.Single(stored.Config.Rag.Instances);
        Assert.Equal(["source", "target"], rag.AgentIds);
        Assert.Equal(["support"], rag.AllowedRoles);
        Assert.Empty(rag.AllowedTenantIds);
        Assert.Equal("v1.secret", rag.ApiKey);
        Assert.Equal("0", (await host.Agents.GetAsync("tenant-a", "target"))!.CurrentVersion);
    }

    [Fact]
    public async Task RagBindings_HiddenOwnersAndHiddenSourcesCannotBeChanged()
    {
        await using var host = await OwnershipHost.StartAsync();
        host.Agents.Seed("tenant-a", "source", config => config.Rag.Instances.Add(
            new RagInstanceConfig { Id = "kb", AgentIds = ["source", "hidden"] }));
        host.Agents.Seed("tenant-a", "hidden");
        const string path = "/api/v1/admin/rag/kb/agents?agentId=source";
        var clear = new { sourceVersion = "0", agentIds = Array.Empty<string>() };
        host.Denied.Add("hidden");
        var rows = await host.Client.GetFromJsonAsync<JsonElement[]>("/api/v1/admin/rag/instances");
        var row = Assert.Single(rows!);
        Assert.DoesNotContain("hidden", row.GetRawText());
        Assert.True(!row.TryGetProperty("sourceVersion", out var version) || version.ValueKind == JsonValueKind.Null);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client.PutAsJsonAsync(path, clear)).StatusCode);
        host.Denied.Clear();
        host.Denied.Add("source");
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.PutAsJsonAsync(path, clear)).StatusCode);
        host.Denied.Clear();
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PutAsJsonAsync(path,
            new { sourceVersion = "0", agentIds = new[] { "missing" } })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.PutAsJsonAsync(path, clear)).StatusCode);
        Assert.Empty((await host.Agents.GetAsync("tenant-a", "source"))!.Config.Rag.Instances.Single().AgentIds!);
    }
}
