using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Files;
using OpenAgent.Engine.Management.Skills;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;
using OpenAgent.Contracts.Responses;
using OpenAgent.Contracts.Security;
using OpenAgent.Contracts.Skills;
using OpenAgent.Engine.Abstractions;
using OpenAgent.Engine.Config;
using OpenAgent.Engine.Host.Endpoints.Admin;
using OpenAgent.Engine.Host.Endpoints.Admin.Skills;
using OpenAgent.Engine.Host.Endpoints.Agents;
using OpenAgent.Engine.Host.Extensions;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Tests.TestDoubles;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public partial class ConfigurationEndpointTests
{
    [Fact]
    public async Task LegacyInlineMcp_NullToolsAndSameHostRoundTripIndependently()
    {
        await using OwnershipHost host = await OwnershipHost.StartAsync();
        host.Agents.Seed("tenant-a", "alpha", config => config.Mcp.Servers =
        [
            new() { Name = "example.test", Url = "https://example.test/a", DisabledTools = null! },
            new() { Name = "example.test", Url = "https://example.test/b", DisabledTools = ["hidden"] }
        ]);
        const string path = "/api/v1/admin/agents/alpha";
        var draft = (await host.Client.GetFromJsonAsync<AgentConfigEntity>(path))!;
        Assert.Empty(draft.Config.Mcp.Servers[0].DisabledTools);
        draft.Config.Mcp.Servers.Reverse();
        draft.Description = "changed";
        (await host.Client.PutAsJsonAsync(path + "/config", draft)).EnsureSuccessStatusCode();
        var stored = (await host.Agents.GetAsync("tenant-a", "alpha"))!.Config.Mcp.Servers;
        // Agent 配置只修改选用列表，旧内联定义保留原顺序和各自的工具设置。
        Assert.Equal("https://example.test/a", stored[0].Url);
        Assert.Empty(stored[0].DisabledTools);
        Assert.Equal("https://example.test/b", stored[1].Url);
        Assert.Equal("hidden", Assert.Single(stored[1].DisabledTools));
    }

    [Fact]
    public async Task Mcp_RecreatedProfileRejectsOldDraftAndDestructiveOperations()
    {
        await using OwnershipHost host = await OwnershipHost.StartAsync();
        host.Agents.Seed("tenant-a", "alpha");
        const string path = "/api/v1/admin/mcp/tools";
        var profile = new { name = "tools", url = "https://example.test/mcp", agentIds = new[] { "alpha" } };
        (await host.Client.PutAsJsonAsync(path + "?createOnly=true", profile)).EnsureSuccessStatusCode();
        var draft = Assert.Single((await host.Client.GetFromJsonAsync<McpServerConfig[]>("/api/v1/admin/mcp"))!);
        Assert.NotNull(draft.Revision);
        (await host.Client.DeleteAsync($"{path}?revision={draft.Revision}")).EnsureSuccessStatusCode();
        (await host.Client.PutAsJsonAsync(path + "?createOnly=true", profile)).EnsureSuccessStatusCode();
        draft.Url = "https://old.test/mcp";
        draft.AgentIds = null;
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PutAsJsonAsync(path + "?createOnly=false", draft)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PutAsJsonAsync(path + "?expectedExists=true", draft)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PutAsJsonAsync($"{path}/agents?revision={draft.Revision}",
            new { agentIds = Array.Empty<string>() })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.DeleteAsync($"{path}?revision={draft.Revision}")).StatusCode);
        var current = (await host.Client.GetFromJsonAsync<McpServerConfig>(path))!;
        Assert.Equal(profile.url, current.Url);
        Assert.Equal("alpha", Assert.Single(current.AgentIds!));
        Assert.NotEqual(draft.Revision, current.Revision);
        current.Url = "https://new.test/mcp";
        (await host.Client.PutAsJsonAsync(path + "?expectedExists=true", current)).EnsureSuccessStatusCode();
        Assert.Equal(current.Url, (await host.Client.GetFromJsonAsync<McpServerConfig>(path))!.Url);
    }

    [Fact]
    public async Task Rag_RecreatedInstanceRejectsStaleEditsAndDeletes()
    {
        await using OwnershipHost host = await OwnershipHost.StartAsync();
        host.Agents.Seed("tenant-a", "alpha");
        const string path = "/api/v1/admin/rag/docs?agentId=alpha";
        var profile = new { id = "docs", apiEndpoint = "https://example.test/docs" };
        (await host.Client.PutAsJsonAsync(path + "&createOnly=true", profile)).EnsureSuccessStatusCode();
        var draft = Assert.Single((await host.Client.GetFromJsonAsync<AgentRagInstance[]>("/api/v1/admin/rag/instances"))!).Instance;
        Assert.NotNull(draft.Revision);
        (await host.Client.DeleteAsync($"{path}&revision={draft.Revision}")).EnsureSuccessStatusCode();
        (await host.Client.PutAsJsonAsync(path + "&createOnly=true", profile)).EnsureSuccessStatusCode();
        draft.ApiEndpoint = "https://old.test/docs";
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PutAsJsonAsync(path + "&createOnly=false", draft)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.DeleteAsync($"{path}&revision={draft.Revision}")).StatusCode);
        var current = Assert.Single((await host.Agents.GetAsync("tenant-a", "alpha"))!.Config.Rag.Instances);
        Assert.Equal(profile.apiEndpoint, current.ApiEndpoint);
        Assert.NotEqual(draft.Revision, current.Revision);
    }

    [Fact]
    public async Task Rag_RotatingKeyPreservesReferenceAndOldDraftCannotClearTheKey()
    {
        await using OwnershipHost host = await OwnershipHost.StartAsync();
        host.Agents.Seed("tenant-a", "alpha", c => c.Rag.Instances.Add(new()
        {
            Id = "docs", ApiEndpoint = "https://example.test/docs", ApiKeySecretRef = "existing-ref", AgentIds = ["alpha"]
        }));
        const string path = "/api/v1/admin/rag/docs?agentId=alpha";
        var stale = new { id = "docs", name = "late", apiEndpoint = "https://example.test/docs", apiKeySecretRef = "existing-ref", apiKey = "" };
        (await host.Client.PutAsJsonAsync(path + "&createOnly=false", stale with { apiKey = "replacement" })).EnsureSuccessStatusCode();
        var current = Assert.Single((await host.Client.GetFromJsonAsync<AgentRagInstance[]>("/api/v1/admin/rag/instances"))!).Instance;
        Assert.Equal("existing-ref", current.ApiKeySecretRef);
        Assert.Empty(current.ApiKey);
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PutAsJsonAsync(path + "&createOnly=false", stale)).StatusCode);
        current.Name = "rename";
        (await host.Client.PutAsJsonAsync(path + "&createOnly=false", current)).EnsureSuccessStatusCode();
        (await host.Client.PutAsJsonAsync(path, stale)).EnsureSuccessStatusCode();
        var saved = Assert.Single((await host.Agents.GetAsync("tenant-a", "alpha"))!.Config.Rag.Instances);
        Assert.StartsWith("v1.", saved.ApiKey);
        Assert.Equal("existing-ref", saved.ApiKeySecretRef);
        (await host.Client.PutAsJsonAsync(path, stale with { apiKey = "other", apiEndpoint = "https://new.test" })).EnsureSuccessStatusCode();
        Assert.Empty(Assert.Single((await host.Agents.GetAsync("tenant-a", "alpha"))!.Config.Rag.Instances).ApiKeySecretRef);
    }

    [Fact]
    public async Task LegacySkillRemoval_HiddenOwnerStillReturnsForbidden()
    {
        await using OwnershipHost host = await OwnershipHost.StartAsync();
        host.Agents.Seed("tenant-a", "alpha");
        host.Agents.Seed("tenant-a", "beta");
        host.Skills.Seed(new() { Id = "reports", Name = "reports", TenantId = "tenant-a", AgentIds = ["alpha", "beta"], IsClassified = true });
        host.Denied.Add("beta");
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client.DeleteAsync("/api/v1/admin/skills/alpha/reports")).StatusCode);
    }

    [Fact]
    public async Task ConditionalMcpEditCannotReviveDeletedServer()
    {
        await using OwnershipHost host = await OwnershipHost.StartAsync();
        host.Agents.Seed("tenant-a", "agent-a");
        const string path = "/api/v1/admin/mcp/tools";
        var profile = new { name = "tools", url = "https://tools.test/mcp", agentIds = new[] { "agent-a" } };
        (await host.Client.PutAsJsonAsync(path + "?createOnly=true", profile)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PutAsJsonAsync(path + "?createOnly=true", profile)).StatusCode);
        (await host.Client.DeleteAsync(path)).EnsureSuccessStatusCode();
        var edit = await host.Client.PutAsJsonAsync(path + "?createOnly=false", new { profile.name, profile.url });
        Assert.Equal(HttpStatusCode.Conflict, edit.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task RagNameCollisionAndEndpointChangeCannotReuseSecret()
    {
        await using OwnershipHost host = await OwnershipHost.StartAsync();
        host.Agents.Seed("tenant-a", "agent-a", config => config.Rag.Instances.Add(new RagInstanceConfig
        {
            Id = "existing", AgentIds = ["agent-a"], ApiEndpoint = "https://first.example.test", ApiKeySecretRef = "config-ref"
        }));
        const string path = "/api/v1/admin/rag/existing?agentId=agent-a";
        var draft = new { id = "existing", name = "demo", agentIds = Array.Empty<string>(), apiEndpoint = "https://second.example.test" };
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PutAsJsonAsync(path + "&createOnly=true", draft)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PutAsJsonAsync(path + "&createOnly=false", draft)).StatusCode);
        var saved = Assert.Single((await host.Agents.GetAsync("tenant-a", "agent-a"))!.Config.Rag.Instances);
        Assert.Equal("config-ref", saved.ApiKeySecretRef);
        Assert.Equal("https://first.example.test", saved.ApiEndpoint);
        Assert.Equal("agent-a", Assert.Single(saved.AgentIds!));
    }

    [Fact]
    public async Task NullLegacyListsDoNotBlockOtherAgents()
    {
        var agents = new InMemoryAgentConfigRepository();
        var configuration = new ConfigurationService(agents, new InMemoryLlmConfigRepository(), new FakeRedisConnectionProvider { IsAvailable = false },
            Options.Create(new AgentConfigSourceOptions()), new ConfigurationSecretResolver(new ConfigurationBuilder().Build()),
            NullLogger<ConfigurationService>.Instance);
        agents.Seed("tenant-a", "good", c => c.Mcp.EnabledServerIds.Add("private"));
        agents.Seed("tenant-a", "legacy", c =>
        {
            c.Mcp = JsonSerializer.Deserialize<McpConfig>("""{"EnabledServerIds":null}""")!;
            c.Skills = JsonSerializer.Deserialize<SkillsConfig>("""{"EnabledSkills":null}""")!;
        });
        Assert.NotNull(await configuration.GetConfigAsync("good", "tenant-a"));
        var bindings = await LegacyBindings.LoadAsync(agents, "tenant-a", default);
        Assert.Equal("good", Assert.Single(bindings.McpOwners("private")));
    }

    [Fact]
    public async Task McpRoutes_NewServerIsGenericAndInvisibleServersStayInvisible()
    {
        await using OwnershipHost host = await OwnershipHost.StartAsync();
        host.Agents.Seed("tenant-a", "agent-a");
        host.Agents.Seed("tenant-a", "agent-b");
        using HttpResponseMessage created = await host.Client.PutAsJsonAsync("/api/v1/admin/mcp/tools",
            new McpServerConfig { Name = "tools", Url = "https://tools.test/mcp" });
        created.EnsureSuccessStatusCode();
        Assert.Equal([], (await created.Content.ReadFromJsonAsync<McpServerConfig>())!.AgentIds);

        using HttpResponseMessage unknown = await host.Client.PutAsJsonAsync("/api/v1/admin/mcp/tools/agents",
            new { agentIds = new[] { "missing-agent" } });
        // 归属只能指向本租户内存在且当前用户有权限的 Agent。
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);

        using HttpResponseMessage assigned = await host.Client.PutAsJsonAsync("/api/v1/admin/mcp/tools/agents",
            new { agentIds = new[] { "agent-a" } });
        assigned.EnsureSuccessStatusCode();
        Assert.Equal(["agent-a"], (await assigned.Content.ReadFromJsonAsync<McpServerConfig>())!.AgentIds);

        const string root = "/api/v1/admin/mcp";
        const string path = root + "/tools";
        // Agent 视图即使由拥有两个 Agent 权限的管理员打开，也不能借此修改另一 Agent。
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PutAsJsonAsync(path + "/agents?agentId=agent-a",
            new { agentIds = new[] { "agent-a", "agent-b" } })).StatusCode);
        var takeover = new McpServerConfig { Name = "tools", Url = "https://other.test", AgentIds = ["agent-b"] };
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PutAsJsonAsync(path + "?agentId=agent-a", takeover)).StatusCode);
        Assert.Equal("tools", Assert.Single((await host.Client.GetFromJsonAsync<McpServerConfig[]>(root + "?agentId=agent-a"))!).Name);
        Assert.Empty((await host.Client.GetFromJsonAsync<McpServerConfig[]>(root + "?agentId=agent-b"))!);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync(path + "?agentId=agent-b")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PutAsJsonAsync(path + "/agents?agentId=agent-b",
            new { agentIds = Array.Empty<string>() })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync(root + "?agentId=agent-a&agentId=agent-b")).StatusCode);

        host.Denied.Add("agent-a");
        Assert.Empty((await host.Client.GetFromJsonAsync<McpServerConfig[]>(root))!);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync(root + "?agentId=agent-a")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync(path + "/tools")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.PutAsJsonAsync(path, takeover)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.PostAsJsonAsync(McpTestRoute, takeover)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.DeleteAsync(path)).StatusCode);
        using HttpResponseMessage unassign = await host.Client.PutAsJsonAsync(path + "/agents",
            new { agentIds = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.NotFound, unassign.StatusCode);
    }

    [Fact]
    public async Task McpRoutes_SharedBindingsOnlyExposeAccessibleOwnersAndProtectSharedDefinitions()
    {
        await using OwnershipHost host = await OwnershipHost.StartAsync();
        foreach (string id in new[] { "alpha", "beta", "gamma" }) host.Agents.Seed("tenant-a", id);
        const string root = "/api/v1/admin/mcp";
        const string path = root + "/shared";
        const string binding = path + "/agents";
        var config = new McpServerConfig { Name = "shared", Url = "https://shared.test", AgentIds = ["beta", "alpha"] };
        using var created = await host.Client.PutAsJsonAsync(path, config);
        created.EnsureSuccessStatusCode();
        var saved = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(saved.GetProperty("canEditDefinition").GetBoolean());
        Assert.Equal(["alpha", "beta"], saved.GetProperty("agentIds").Deserialize<List<string>>());
        Assert.Empty((await host.Client.GetFromJsonAsync<McpServerConfig[]>(root + "?agentId=gamma"))!);
        var scoped = (await host.Client.GetFromJsonAsync<McpServerConfig[]>(root + "?agentId=beta"))!;
        Assert.Equal(["beta"], Assert.Single(scoped).AgentIds);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PutAsJsonAsync(path + "?agentId=beta", config)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.DeleteAsync(path + "?agentId=alpha")).StatusCode);

        host.Denied.Add("beta");
        var partial = await host.Client.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(["alpha"], partial.GetProperty("agentIds").Deserialize<List<string>>());
        Assert.False(partial.GetProperty("canEditDefinition").GetBoolean());
        Assert.DoesNotContain("beta", partial.GetRawText());
        using var forged = await host.Client.PutAsJsonAsync(path,
            new { name = "shared", url = "https://forged.test", agentIds = new[] { "alpha" }, canEditDefinition = true });
        Assert.Equal(HttpStatusCode.Forbidden, forged.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client.DeleteAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await host.Client.PutAsJsonAsync(binding, new { agentIds = Array.Empty<string>() })).StatusCode);
        using var changed = await host.Client.PutAsJsonAsync(binding, new { agentIds = new[] { "gamma" } });
        changed.EnsureSuccessStatusCode();
        Assert.DoesNotContain("beta", await changed.Content.ReadAsStringAsync());
        var visible = await changed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(["gamma"], visible.GetProperty("agentIds").Deserialize<List<string>>());
        Assert.False(visible.GetProperty("canEditDefinition").GetBoolean());
        Assert.Equal(config.Url, visible.GetProperty("url").GetString());

        using var removed = await host.Client.PutAsJsonAsync(binding + "?agentId=gamma", new { agentIds = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.BadRequest, removed.StatusCode);
        host.Denied.Clear();
        Assert.Equal(["beta", "gamma"], (await host.Client.GetFromJsonAsync<McpServerConfig>(path))!.AgentIds);
        using var generic = await host.Client.PutAsJsonAsync(binding, new { agentIds = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.OK, generic.StatusCode);
        Assert.Empty((await generic.Content.ReadFromJsonAsync<McpServerConfig>())!.AgentIds!);

        // 全局明细可以一次改成其他名单，无需先设为通用。
        (await host.Client.PutAsJsonAsync(binding, new { agentIds = new[] { "alpha", "gamma" } })).EnsureSuccessStatusCode();
        config.AgentIds = ["beta"];
        (await host.Client.PutAsJsonAsync(path, config)).EnsureSuccessStatusCode();
        Assert.Equal(["beta"], (await host.Client.GetFromJsonAsync<McpServerConfig>(path))!.AgentIds);
    }

    [Fact]
    public async Task AgentConfig_SaveDoesNotExposeOrAdoptForeignInlineMcp()
    {
        await using OwnershipHost host = await OwnershipHost.StartAsync();
        host.Agents.Seed("tenant-a", "alpha", config => config.Mcp.Servers =
        [
            new() { Name = "foreign", Url = "https://foreign.test", TenantId = "tenant-b" },
            new() { Name = "local", Url = "https://local.test", AgentIds = ["alpha", "beta"] }
        ]);
        const string path = "/api/v1/admin/agents/alpha";
        var agent = (await host.Client.GetFromJsonAsync<AgentConfigEntity>(path))!;
        Assert.Equal("local", Assert.Single(agent.Config.Mcp.Servers).Name);
        Assert.Equal(["alpha"], agent.Config.Mcp.Servers.Single().AgentIds);
        agent.Description = "updated";
        using var response = await host.Client.PutAsJsonAsync(path + "/config", agent);
        response.EnsureSuccessStatusCode();
        Assert.DoesNotContain("foreign", await response.Content.ReadAsStringAsync());
        var stored = (await host.Agents.GetAsync("tenant-a", "alpha"))!.Config.Mcp.Servers;
        Assert.Equal("tenant-b", Assert.Single(stored, server => server.Name == "foreign").TenantId);
        Assert.Equal("tenant-a", Assert.Single(stored, server => server.Name == "local").TenantId);
        Assert.Equal(["alpha", "beta"], Assert.Single(stored, server => server.Name == "local").AgentIds);
    }

    [Fact]
    public async Task AgentConfig_DoesNotLeakOrOverwriteIndependentMcpBindings()
    {
        await using OwnershipHost host = await OwnershipHost.StartAsync();
        host.Agents.Seed("tenant-a", "alpha");
        host.Agents.Seed("tenant-a", "beta", config => config.Mcp = new()
        {
            EnabledServerIds = ["PRIVATE", "legacy"],
            Servers = [new() { Name = "private", Url = "https://private.test" },
                new() { Name = "inline", Url = "https://standalone.test" }]
        });
        using var assigned = await host.Client.PutAsJsonAsync("/api/v1/admin/mcp/private",
            new McpServerConfig { Name = "private", Url = "https://private.test", AgentIds = ["alpha"] });
        assigned.EnsureSuccessStatusCode();
        host.Denied.Add("alpha");
        const string path = "/api/v1/admin/agents/beta";
        var agent = (await host.Client.GetFromJsonAsync<AgentConfigEntity>(path))!;
        Assert.Equal("inline", Assert.Single(agent.Config.Mcp.Servers).Name);
        Assert.Equal(["legacy"], agent.Config.Mcp.EnabledServerIds);
        using var saved = await host.Client.PutAsJsonAsync(path + "/config", agent);
        saved.EnsureSuccessStatusCode();
        Assert.DoesNotContain("private", await saved.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, (await host.Agents.GetAsync("tenant-a", "beta"))!.Config.Mcp.Servers.Count);
        var current = (await host.Client.GetFromJsonAsync<AgentConfigEntity>(path))!;
        current.Config.Mcp.EnabledServerIds.Add("forged");
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PutAsJsonAsync(path + "/config", current)).StatusCode);
        current.Config.Mcp.EnabledServerIds.Remove("forged");
        current.Config.Mcp.EnabledServerIds.Add("PRIVATE");
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PutAsJsonAsync(path + "/config", current)).StatusCode);
        current.Config.Mcp.EnabledServerIds.Remove("PRIVATE");
        current.Config.Mcp.Servers.Clear();
        using var removed = await host.Client.PutAsJsonAsync(path + "/config", current);
        removed.EnsureSuccessStatusCode();
        var stored = (await host.Agents.GetAsync("tenant-a", "beta"))!.Config.Mcp;
        // 省略或清空回传的内嵌定义也不会删除资源。
        Assert.Equal(["private", "inline"], stored.Servers.Select(server => server.Name));
        Assert.Equal(["PRIVATE", "legacy"], stored.EnabledServerIds);
    }

    [Fact]
    public async Task InlineMcp_RoundTripPreservesSecretsAndDisabledToolsWithoutRedirectingThem()
    {
        await using OwnershipHost host = await OwnershipHost.StartAsync();
        host.Agents.Seed("tenant-a", "alpha", config => config.Mcp.Servers.Add(new()
        {
            Name = "srv", Url = "https://example.test/mcp", TokenHeader = "Authorization",
            Token = "v1.fake", DisabledTools = ["hidden"]
        }));
        const string url = "/api/v1/admin/agents/alpha";
        var entity = await host.Client.GetFromJsonAsync<AgentConfigEntity>(url);
        var server = Assert.Single(entity!.Config.Mcp.Servers);
        Assert.Null(server.Token);
        Assert.Null(server.TokenHeader);
        Assert.Equal(new[] { "hidden" }, server.DisabledTools);
        server.DisabledTools = [];
        using var saved = await host.Client.PutAsJsonAsync(url + "/config", entity);
        saved.EnsureSuccessStatusCode();
        var stored = Assert.Single((await host.Agents.GetAsync("tenant-a", "alpha"))!.Config.Mcp.Servers);
        Assert.Equal("v1.fake", stored.Token);
        Assert.Equal("Authorization", stored.TokenHeader);
        Assert.Equal(new[] { "hidden" }, stored.DisabledTools);
        entity = (await host.Client.GetFromJsonAsync<AgentConfigEntity>(url))!;
        Assert.Single(entity.Config.Mcp.Servers).Url = "https://different.test/mcp";
        using var rejected = await host.Client.PutAsJsonAsync(url + "/config", entity);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
    }

    [Fact]
    public async Task AgentRoutes_PersistDefaultModelAndHideRestrictedAgents()
    {
        await using OwnershipHost host = await OwnershipHost.StartAsync();
        host.Llms.Seed("tenant-a", "primary");
        host.Agents.Seed("tenant-a", "restricted");
        host.Denied.Add("restricted");
        AgentConfigEntity entity = new()
        {
            AgentId = "support",
            Name = "Support",
            Config = new AgentConfig { OpenCode = new OpenCodeConfig { DefaultLlmProfileId = "primary" } }
        };

        using HttpResponseMessage saved = await host.Client.PutAsJsonAsync("/api/v1/admin/agents/support/config", entity);
        saved.EnsureSuccessStatusCode();
        using JsonDocument config = JsonDocument.Parse(await host.Client.GetStringAsync("/api/v1/admin/agents/support"));
        Assert.Equal("primary", config.RootElement.GetProperty("config").GetProperty("openCode")
            .GetProperty("defaultLlmProfileId").GetString());

        entity.Config.OpenCode.DefaultLlmProfileId = "missing";
        using HttpResponseMessage rejected = await host.Client.PutAsJsonAsync("/api/v1/admin/agents/support/config", entity);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);

        using JsonDocument agents = JsonDocument.Parse(await host.Client.GetStringAsync("/api/v1/admin/agents"));
        JsonElement support = Assert.Single(agents.RootElement.EnumerateArray());
        Assert.Equal("support", support.GetProperty("agentId").GetString());
        Assert.Equal("primary", support.GetProperty("defaultLlmProfileId").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync("/api/v1/admin/agents/restricted")).StatusCode);
        entity.AgentId = "restricted";
        Assert.Equal(HttpStatusCode.NotFound,
            (await host.Client.PutAsJsonAsync("/api/v1/admin/agents/restricted/config", entity)).StatusCode);
    }

    [Fact]
    public async Task AgentCatalog_ExposesDefaultModelProfile()
    {
        await using OwnershipHost host = await OwnershipHost.StartAsync();
        host.Agents.Seed("tenant-a", "support", config => config.OpenCode.DefaultLlmProfileId = "primary");

        using JsonDocument catalog = JsonDocument.Parse(await host.Client.GetStringAsync("/api/v1/agent/agents"));

        Assert.Equal("primary", Assert.Single(catalog.RootElement.EnumerateArray()).GetProperty("defaultLlmProfileId").GetString());
    }

    [Fact]
    public async Task SkillRoutes_UploadWithAgentAndFilterCatalogByAgentAccess()
    {
        await using OwnershipHost host = await OwnershipHost.StartAsync();
        host.Agents.Seed("tenant-a", "agent-a");
        using HttpResponseMessage owned = await host.UploadSkillAsync("lookup.md", "agent-a");
        owned.EnsureSuccessStatusCode();
        Assert.Equal(["agent-a"], (await owned.Content.ReadFromJsonAsync<SkillUploadResponse>())!.Skill!.AgentIds);
        using HttpResponseMessage generic = await host.UploadSkillAsync("generic.md");
        generic.EnsureSuccessStatusCode();
        Assert.Equal([], (await generic.Content.ReadFromJsonAsync<SkillUploadResponse>())!.Skill!.AgentIds);

        using var detach = await host.Client.DeleteAsync("/api/v1/admin/skills/agent-a/lookup");
        Assert.Equal(HttpStatusCode.Conflict, detach.StatusCode);
        var unchanged = await host.Client.GetFromJsonAsync<SkillInstanceConfig[]>("/api/v1/admin/skills");
        Assert.Equal(["agent-a"], unchanged!.Single(item => item.Id == "lookup").AgentIds);

        using HttpResponseMessage unassigned = await host.Client.PutAsJsonAsync("/api/v1/admin/skills/lookup/agents",
            new { agentIds = (string[]?)null });
        unassigned.EnsureSuccessStatusCode();
        Assert.Equal([], (await unassigned.Content.ReadFromJsonAsync<SkillInstanceConfig>())!.AgentIds);

        host.Skills.Seed(new SkillInstanceConfig
        {
            Id = "hidden", Name = "hidden", TenantId = "tenant-a", Type = SkillTypes.AgentSkill,
            AgentIds = ["agent-a"], IsClassified = true
        });
        host.Denied.Add("agent-a");

        using JsonDocument listed = JsonDocument.Parse(await host.Client.GetStringAsync("/api/v1/admin/skills"));
        Assert.Equal(["generic", "lookup"], listed.RootElement.EnumerateArray().Select(item => item.GetProperty("skillId").GetString()));
        using HttpResponseMessage invisible = await host.Client.PutAsJsonAsync("/api/v1/admin/skills/hidden/agents",
            new { agentIds = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.NotFound, invisible.StatusCode);
        // 归属里有无权限的 Agent 时不能上传给它。
        using HttpResponseMessage deniedUpload = await host.UploadSkillAsync("denied.md", "agent-a");
        Assert.Equal(HttpStatusCode.BadRequest, deniedUpload.StatusCode);
    }

    [Fact]
    public async Task RagRoutes_ListInstancesOnlyForAccessibleAgents()
    {
        await using OwnershipHost host = await OwnershipHost.StartAsync();
        host.Agents.Seed("tenant-a", "agent-a",
            config => config.Rag.Instances.Add(new RagInstanceConfig { Id = "kb-a", Name = "A", ApiKey = "v1.protected" }));
        host.Agents.Seed("tenant-a", "agent-b",
            config => config.Rag.Instances.Add(new RagInstanceConfig { Id = "kb-b", Name = "B" }));
        host.Denied.Add("agent-b");

        using JsonDocument listed = JsonDocument.Parse(await host.Client.GetStringAsync("/api/v1/admin/rag/instances"));

        JsonElement instance = Assert.Single(listed.RootElement.EnumerateArray());
        Assert.Equal("agent-a", instance.GetProperty("agentId").GetString());
        Assert.Equal("kb-a", instance.GetProperty("instance").GetProperty("id").GetString());
        Assert.Equal(string.Empty, instance.GetProperty("instance").GetProperty("apiKey").GetString());
        Assert.Equal(HttpStatusCode.NotFound,
            (await host.Client.GetAsync("/api/v1/admin/rag?agentId=agent-b")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await host.Client.DeleteAsync("/api/v1/admin/rag/kb-b?agentId=agent-b")).StatusCode);
    }

    [Fact]
    public async Task SharedRag_IsVisibleWithoutDisclosingStorageAgent()
    {
        await using OwnershipHost host = await OwnershipHost.StartAsync();
        host.Agents.Seed("tenant-a", "agent-a", _ => { });
        host.Agents.Seed("tenant-a", "agent-b", config =>
        {
            config.Rag.Instances.Add(new RagInstanceConfig { Id = "shared", AgentIds = ["agent-a", "agent-b"] });
            config.Rag.Instances.Add(new RagInstanceConfig { Id = "private", AgentIds = ["agent-b"] });
        });
        host.Denied.Add("agent-b");

        string json = await host.Client.GetStringAsync("/api/v1/admin/rag/instances");
        Assert.Contains("shared", json, StringComparison.Ordinal);
        Assert.DoesNotContain("private", json, StringComparison.Ordinal);
        Assert.DoesNotContain("agent-b", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Catalogs_ExposeOnlyGenericOrIntersectingBindingsEvenWhenNoAgentIsAccessible()
    {
        await using OwnershipHost host = await OwnershipHost.StartAsync();
        host.Agents.Seed("tenant-a", "alpha");
        host.Agents.Seed("tenant-a", "beta", config =>
        {
            config.Rag.Instances.Add(new RagInstanceConfig { Id = "common", AgentIds = [] });
            config.Rag.Instances.Add(new RagInstanceConfig { Id = "shared", AgentIds = ["alpha", "beta"] });
            config.Rag.Instances.Add(new RagInstanceConfig { Id = "hidden", AgentIds = ["beta"] });
        });
        Dictionary<string, List<string>> scopes = new()
        {
            ["common"] = [], ["shared"] = ["alpha", "beta"], ["hidden"] = ["beta"]
        };
        foreach (var (id, owners) in scopes)
        {
            host.Skills.Seed(new SkillInstanceConfig
            {
                Id = id, Name = id, TenantId = "tenant-a", Type = SkillTypes.AgentSkill, AgentIds = owners
            });
            using var response = await host.Client.PutAsJsonAsync($"/api/v1/admin/mcp/{id}",
                new McpServerConfig { Name = id, Url = "https://example.test/mcp", AgentIds = owners });
            response.EnsureSuccessStatusCode();
        }

        host.Denied.Add("beta");
        foreach (string resource in new[] { "skills", "mcp", "rag/instances" })
        {
            string url = $"/api/v1/admin/{resource}";
            string visible = await host.Client.GetStringAsync(url);
            Assert.Contains("common", visible, StringComparison.Ordinal);
            Assert.Contains("shared", visible, StringComparison.Ordinal);
            Assert.DoesNotContain("hidden", visible, StringComparison.Ordinal);
            Assert.DoesNotContain("beta", visible, StringComparison.Ordinal);
            host.Denied.Add("alpha");
            using var generic = JsonDocument.Parse(await host.Client.GetStringAsync(url));
            Assert.Contains("common", Assert.Single(generic.RootElement.EnumerateArray()).GetRawText(), StringComparison.Ordinal);
            host.Denied.Remove("alpha");
        }
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync("/api/v1/admin/skills/hidden")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync("/api/v1/admin/skills/hidden/source")).StatusCode);
    }

    private sealed class OwnershipHost : IAsyncDisposable
    {
        private WebApplication? _app;

        internal HttpClient Client { get; } = new() { BaseAddress = new Uri("http://127.0.0.1:1") };
        internal HashSet<string> Denied { get; } = new(StringComparer.Ordinal);
        internal InMemoryAgentConfigRepository Agents { get; } = new();
        internal InMemorySkillCatalogStore Skills { get; } = new();
        internal InMemoryLlmConfigRepository Llms { get; } = new();
        private readonly ScenarioObjectStore _objects = new(Path.Combine(Path.GetTempPath(), $"oa-skills-{Guid.NewGuid():N}"));

        internal static async Task<OwnershipHost> StartAsync(HttpMessageHandler? modelProbe = null)
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            OwnershipHost host = new();
            if (modelProbe != null)
            {
                builder.Services.AddConfigurationProbeClient().ConfigurePrimaryHttpMessageHandler(() => modelProbe);
                builder.Services.AddHttpClient(ConfigurationProbeClient.Images).ConfigurePrimaryHttpMessageHandler(() => modelProbe);
            }
            builder.Services.AddSingleton(host.Agents);
            builder.Services.AddSingleton<IAgentConfigRepository>(host.Agents);
            builder.Services.AddSingleton(host.Skills);
            builder.Services.AddSingleton<ISkillCatalogStore>(host.Skills);
            builder.Services.AddSingleton<ISkillCatalog>(host.Skills);
            builder.Services.AddSingleton(host.Llms);
            builder.Services.AddSingleton<ILlmConfigRepository>(host.Llms);
            builder.Services.AddSingleton<IFileObjectStore>(host._objects);
            builder.Services.AddSingleton<ISkillPackageManagementService, SkillPackageManagementService>();
            InMemoryMcpConfigRepository mcp = new();
            builder.Services.AddSingleton(mcp);
            builder.Services.AddSingleton<IMcpConfigRepository>(mcp);
            builder.Services.AddSingleton(new ResourceOwnership(host.Agents, mcp, host.Skills));
            ConfigurationService configuration = new(
                host.Agents, host.Llms, new FakeRedisConnectionProvider { IsAvailable = false },
                Options.Create(new AgentConfigSourceOptions()),
                new ConfigurationSecretResolver(new ConfigurationBuilder().Build()),
                NullLogger<ConfigurationService>.Instance);
            builder.Services.AddSingleton(configuration);
            builder.Services.AddSingleton<IAgentConfigProvider>(configuration);
            builder.Services.AddSingleton<IRoleAccessStore>(new DenyingRoleAccessStore(host.Denied));
            builder.Services.AddAuthentication("Test")
                .AddScheme<AuthenticationSchemeOptions, TenantAuthenticationHandler>("Test", _ => { });
            builder.Services.AddAuthorization();
            host._app = builder.Build();
            host._app.UseAuthentication();
            host._app.UseAuthorization();
            host._app.UseMiddleware<AgentUserContextMiddleware>();
            host._app.MapConfigurationEndpoints();
            host._app.MapManagementEndpoints();
            host._app.MapGroup("/api/v1/agent").RequireAuthorization().MapAgentCatalog();
            await host._app.StartAsync();
            host.Client.BaseAddress = new Uri(host._app.Urls.Single());
            host.Client.DefaultRequestHeaders.Add("X-Test-Tenant", "tenant-a");
            return host;
        }

        internal async Task<HttpResponseMessage> UploadSkillAsync(
            string fileName, string? agentId = null, string? status = null, string? currentVersion = null)
        {
            using MultipartFormDataContent form = new();
            if (agentId != null)
            {
                form.Add(new StringContent(agentId), "agentId");
            }
            if (status != null) form.Add(new StringContent(status), "status");
            if (currentVersion != null) form.Add(new StringContent(currentVersion), "currentVersion");
            string name = Path.GetFileNameWithoutExtension(fileName);
            form.Add(new StringContent($"---\nname: {name}\ndescription: test\n---\n# Test"), "file", fileName);
            return await Client.PostAsync("/api/v1/admin/skills/packages", form);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            if (_app != null)
            {
                await _app.DisposeAsync();
            }
            if (Directory.Exists(_objects.Root)) Directory.Delete(_objects.Root, recursive: true);
        }
    }

    private sealed class DenyingRoleAccessStore(HashSet<string> denied) : IRoleAccessStore
    {
        public Task<IReadOnlyList<string>> FindDeniedAgentsAsync(
            string tenantId, SsoIdentity? identity, string[] agentIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(agentIds.Where(denied.Contains).ToArray());

        public Task<AccessRole?> RegisterUserAsync(string tenantId, SsoIdentity identity, string username, string? email = null, string? displayName = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<AccessRole?> GetAssignedRoleAsync(string tenantId, SsoIdentity identity,
            CancellationToken cancellationToken = default) => Task.FromResult<AccessRole?>(null);

        public Task<UserRolePage> ListUsersAsync(string tenantId, string? search, Guid? roleId, bool unassigned, int skip,
            int take, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<UserRoleAssignment>> MatchUsersAsync(string tenantId, string login,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<RoleAccessWriteResult> DeleteUserAsync(string tenantId, Guid userId, long expectedRevision,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<UserRoleSummary> SummarizeUsersAsync(string tenantId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<AccessRole>> ListRolesAsync(string tenantId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<AgentRolePolicy>> ListPoliciesAsync(string tenantId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<AccessRole?> CreateRoleAsync(string tenantId, string name, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<RoleAccessWriteResult> SetUserRoleAsync(string tenantId, Guid userId, Guid? roleId, long expectedRevision,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<RoleAccessWriteResult> CreateInvitationAsync(string tenantId, string login, Guid roleId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<RoleAccessWriteResult> SetInvitationRoleAsync(string tenantId, Guid invitationId, Guid roleId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<bool> DeleteInvitationAsync(string tenantId, Guid invitationId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<RoleAccessWriteResult> SavePolicyAsync(string tenantId, AgentRolePolicy policy,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
