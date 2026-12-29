using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Moq;
using OpenAgent.Application.Capabilities.Mcp;
using OpenAgent.Capabilities.Security;
using OpenAgent.Contracts.Approvals;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Config;
using OpenAgent.Engine.Tests.TestDoubles;
using OpenAgent.Engine.Host.Extensions;
using OpenAgent.Engine.Host.Endpoints.Admin.Mcp;
using OpenAgent.Engine.Host.Middleware;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public partial class ConfigurationEndpointTests
{
    private const string McpTestRoute = "/api/v1/admin/mcp/test-connection";
    private const string RemoteSecret = "remote-private-password-and-response";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task McpSave_StaleEditorCannotRecreateOrOverwriteServer(bool expectedExists)
    {
        await using var admin = await McpAdminHost.StartAsync();
        var config = new McpServerConfig { Name = "docs", Url = "https://example.test/mcp" };
        admin.Repository.Setup(r => r.GetCurrentAsync("tenant-a", "docs", It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedExists ? null : config);
        using var result = await admin.Client.PutAsJsonAsync(
            $"/api/v1/admin/mcp/docs?expectedExists={expectedExists}", config);
        Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
        admin.Repository.Verify(r => r.GetCurrentAsync("tenant-a", "docs", It.IsAny<CancellationToken>()), Times.Once);
        admin.Repository.Verify(r => r.SaveAsync(It.IsAny<string>(), It.IsAny<McpServerConfig>(),
            It.IsAny<McpServerConfig?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("None")]
    public async Task McpTest_NoAuthenticationByDefaultEvenWithStaleToken(string? header)
    {
        await using var server = await McpTestServer.StartAsync();
        await using var admin = await McpAdminHost.StartAsync();
        var config = new McpServerConfig { Name = "docs", Url = server.Url(), TokenHeader = header, Token = "stale" };
        Assert.True((await admin.TestAsync(config)).Success);
        Assert.NotEmpty(server.Credentials);
        Assert.All(server.Credentials, value => Assert.Empty(value));
        admin.Repository.Verify(r => r.GetCurrentAsync("tenant-a", "docs", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("Authorization", "Bearer demo-token")]
    [InlineData("X-API-Key", "demo-token")]
    public async Task McpToken_EncryptedRedactedAndBoundToUrl(string header, string expected)
    {
        await using var server = await McpTestServer.StartAsync();
        var resolver = new ConfigurationSecretResolver(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        await using var admin = await McpAdminHost.StartAsync(services => services.AddSingleton<IAgentSecretResolver>(resolver));
        McpServerConfig? stored = null;
        admin.Repository.Setup(r => r.SaveAsync("tenant-a", It.IsAny<McpServerConfig>(), It.IsAny<McpServerConfig?>(), It.IsAny<CancellationToken>()))
            .Callback<string, McpServerConfig, McpServerConfig?, CancellationToken>((_, config, _, _) => stored = config).ReturnsAsync(true);
        admin.Repository.Setup(r => r.GetCurrentAsync("tenant-a", "docs", It.IsAny<CancellationToken>())).ReturnsAsync(() => stored);
        const string path = "/api/v1/admin/mcp/docs";
        var config = new McpServerConfig { Name = "docs", Url = server.Url(), TokenHeader = header, Token = "demo-token" };
        using var response = await admin.Client.PutAsJsonAsync(path, config);
        response.EnsureSuccessStatusCode();
        Assert.StartsWith("v1.", stored!.Token);
        Assert.DoesNotContain("demo-token", await response.Content.ReadAsStringAsync());
        var redacted = await response.Content.ReadFromJsonAsync<McpServerConfig>();
        Assert.Null(redacted!.Token);
        Assert.Equal(header, redacted.TokenHeader);
        Assert.True((await admin.Client.PutAsJsonAsync(path, redacted)).IsSuccessStatusCode);
        Assert.True((await admin.TestAsync(redacted)).Success);
        Assert.Contains(expected, server.Credentials);
        redacted.Url += "/different";
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsJsonAsync(McpTestRoute, redacted)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PutAsJsonAsync(path, redacted)).StatusCode);
        redacted.TokenHeader = "None";
        Assert.True((await admin.Client.PutAsJsonAsync(path, redacted)).IsSuccessStatusCode);
        Assert.Null(stored.Token);
        admin.Repository.Verify(r => r.GetAsync("tenant-a", "docs", It.IsAny<CancellationToken>()), Times.Never);
        admin.Repository.Verify(r => r.GetCurrentAsync("tenant-a", "docs", It.IsAny<CancellationToken>()), Times.Exactly(6));
        admin.Repository.Verify(r => r.SaveAsync("tenant-a", It.IsAny<McpServerConfig>(), It.IsAny<McpServerConfig?>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Theory]
    [InlineData(McpServerType.Http)]
    [InlineData(McpServerType.SSE)]
    public async Task McpTest_ReadsEveryCatalogPageAndPreservesSchemasWithoutCallingTools(McpServerType type)
    {
        var cursors = new ConcurrentQueue<string?>();
        await using McpTestServer server = await McpTestServer.StartAsync((cursor, _) =>
        {
            cursors.Enqueue(cursor);
            return ValueTask.FromResult(cursor is null
                ? new ListToolsResult { Tools = [CatalogTool()], NextCursor = "second-page" }
                : new ListToolsResult { Tools = [new Tool { Name = "second", InputSchema = Schema("{\"type\":\"object\"}") }] });
        });
        await using McpAdminHost admin = await McpAdminHost.StartAsync();
        var config = new McpServerConfig
        {
            Name = "unsaved", Url = server.Url(type), Type = type, ProtocolVersion = "2024-11-05",
            TenantId = "must-not-override-request-tenant"
        };
        McpConnectionTestResult result = await admin.TestAsync(config);

        Assert.True(result.Success, result.Error);
        Assert.True(result.Connected);
        Assert.Null(result.Error);
        Assert.Equal("Catalog test server", result.ServerName);
        Assert.Equal("2.3.4", result.ServerVersion);
        Assert.Equal("2024-11-05", result.ProtocolVersion);
        Assert.True(result.LatencyMs >= 0);
        Assert.Equal(new string?[] { null, "second-page" }, cursors.ToArray());
        Assert.Equal(["search", "second"], result.Tools.Select(tool => tool.Name));
        McpToolDefinition tool = result.Tools[0];
        Assert.Equal("Search title", tool.Title);
        Assert.Equal("Search the catalog", tool.Description);
        Assert.Equal("query", tool.InputSchema.GetProperty("required")[0].GetString());
        Assert.Equal("integer", tool.InputSchema.GetProperty("properties").GetProperty("options")
            .GetProperty("properties").GetProperty("limit").GetProperty("type").GetString());
        Assert.Equal("string", tool.OutputSchema!.Value.GetProperty("properties").GetProperty("items")
            .GetProperty("items").GetProperty("type").GetString());
        Assert.Null(result.Tools[1].OutputSchema);
        Assert.Equal("2024-11-05", Assert.Single(server.RequestedVersions));
        Assert.DoesNotContain("tools/call", server.Methods);
        Assert.DoesNotContain("resources/list", server.Methods);
        Assert.DoesNotContain("prompts/list", server.Methods);
        admin.Repository.Verify(r => r.GetCurrentAsync("tenant-a", "unsaved", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task McpTest_EmptyCatalogAndAbsentToolsCapabilityAreSuccessful(bool advertiseTools)
    {
        await using McpTestServer server = await McpTestServer.StartAsync(advertiseTools
            ? (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = [] })
            : null);
        await using McpAdminHost admin = await McpAdminHost.StartAsync();
        McpConnectionTestResult result = await admin.TestAsync(new McpServerConfig { Url = server.Url() });
        Assert.True(result.Success, result.Error);
        Assert.True(result.Connected);
        Assert.Empty(result.Tools);
        Assert.Equal(advertiseTools ? 1 : 0, server.Methods.Count(method => method == "tools/list"));
        Assert.DoesNotContain("tools/call", server.Methods);
    }

    [Fact]
    public async Task Tools_RejectStaleCatalogBeforeCallingReplacement()
    {
        await using McpAdminHost admin = await McpAdminHost.StartAsync(services =>
        {
            services.AddSingleton(new Mock<IMcpTrialAuthorization>(MockBehavior.Strict).Object);
            services.AddSingleton(new Mock<IToolApprovalStore>(MockBehavior.Strict).Object);
        });
        var plain = new AgentConfigEntity { AgentId = "plain", TenantId = "tenant-a", Config = new() };
        admin.Agents.Setup(a => a.ListAsync("tenant-a", It.IsAny<CancellationToken>())).ReturnsAsync([plain]);
        admin.Agents.Setup(a => a.GetAsync("tenant-a", "plain", It.IsAny<CancellationToken>())).ReturnsAsync(plain);
        var server = new McpServerConfig { Name = "shared", Url = "https://example.test/mcp", AgentIds = [], Revision = Guid.NewGuid() };
        admin.Repository.Setup(r => r.GetCurrentAsync("tenant-a", "shared", It.IsAny<CancellationToken>())).ReturnsAsync(server);
        const string path = "/api/v1/admin/mcp/shared/tools";
        var revision = Guid.NewGuid();
        var toggle = await admin.Client.PutAsJsonAsync(path, new { name = "search", enabled = false, revision });
        var trial = await admin.Client.PostAsJsonAsync(path + "/test", new { name = "search", agentId = "plain", arguments = new { }, revision });
        Assert.Equal(HttpStatusCode.Conflict, toggle.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, trial.StatusCode);
        admin.Repository.Verify(r => r.GetCurrentAsync("tenant-a", "shared", It.IsAny<CancellationToken>()), Times.Exactly(2));
    }


    [Fact]
    public async Task McpTest_ListFailureKeepsHandshakeMetadataButNeverReturnsPartialCatalogOrRemoteErrors()
    {
        await using McpTestServer server = await McpTestServer.StartAsync((cursor, _) => cursor is null
            ? ValueTask.FromResult(new ListToolsResult { Tools = [CatalogTool()], NextCursor = "broken-page" })
            : throw new McpException(RemoteSecret));
        await using McpAdminHost admin = await McpAdminHost.StartAsync();
        McpConnectionTestResult result = await admin.TestAsync(new McpServerConfig { Url = server.Url() });
        Assert.False(result.Success);
        Assert.True(result.Connected);
        Assert.Equal("Catalog test server", result.ServerName);
        Assert.NotNull(result.ProtocolVersion);
        Assert.Empty(result.Tools);
        Assert.Contains("catalog", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(RemoteSecret, JsonSerializer.Serialize(result), StringComparison.Ordinal);
        Assert.DoesNotContain("tools/call", server.Methods);
    }

    [Fact]
    public async Task McpTest_HttpFailureDoesNotExposeUrlCredentialsQueryOrResponse()
    {
        await using McpTestServer server = await McpTestServer.StartAsync();
        await using McpAdminHost admin = await McpAdminHost.StartAsync();
        string url = server.Url().Replace("http://", $"http://user:{RemoteSecret}@", StringComparison.Ordinal)
            .Replace("/mcp", $"/denied?token={RemoteSecret}", StringComparison.Ordinal);
        McpConnectionTestResult result = await admin.TestAsync(new McpServerConfig { Url = url });
        Assert.False(result.Success);
        Assert.False(result.Connected);
        Assert.Null(result.ServerName);
        Assert.Empty(result.Tools);
        Assert.Contains("HTTP 401", result.Error, StringComparison.Ordinal);
        string payload = JsonSerializer.Serialize(result);
        Assert.DoesNotContain(RemoteSecret, payload, StringComparison.Ordinal);
        Assert.DoesNotContain("user:", payload, StringComparison.Ordinal);
        Assert.DoesNotContain("/denied", payload, StringComparison.Ordinal);
    }

    [Fact]
    public async Task McpTest_ExplicitProtocolVersionMustActuallyBeNegotiated()
    {
        await using McpTestServer server = await McpTestServer.StartAsync();
        await using McpAdminHost admin = await McpAdminHost.StartAsync();
        McpConnectionTestResult result = await admin.TestAsync(new McpServerConfig
        {
            Url = server.Url(), ProtocolVersion = "2099-01-01"
        });
        Assert.False(result.Success);
        Assert.False(result.Connected);
        Assert.Empty(result.Tools);
        Assert.Contains("initialization", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("2099-01-01", Assert.Single(server.RequestedVersions));
    }

    [Fact]
    public async Task McpTest_HttpModeDoesNotFallBackToLegacySse()
    {
        await using McpTestServer server = await McpTestServer.StartAsync();
        await using McpAdminHost admin = await McpAdminHost.StartAsync();
        McpConnectionTestResult result = await admin.TestAsync(new McpServerConfig
        {
            Url = server.Url(McpServerType.SSE), Type = McpServerType.Http
        });
        Assert.False(result.Success);
        Assert.False(result.Connected);
        Assert.DoesNotContain("GET /mcp/sse", server.Requests);
    }

    [Theory]
    [InlineData("", "Http", null)]
    [InlineData("   ", "Http", null)]
    [InlineData("/mcp", "Http", null)]
    [InlineData("file:///private/secret", "Http", null)]
    [InlineData("ftp://example.test/mcp", "Http", null)]
    [InlineData("https://example.test/mcp", "Stdio", null)]
    [InlineData("https://example.test/mcp", "123", null)]
    [InlineData("https://example.test/mcp", "Http", "invalid")]
    [InlineData("https://example.test/mcp", "Http", "2025-02-30")]
    [InlineData("https://example.test/mcp", "Http", "2025-1-1")]
    [InlineData("https://example.test/mcp", "Http", "")]
    public async Task McpTest_RejectsInvalidInputs(string url, string type, string? version)
    {
        await using McpAdminHost admin = await McpAdminHost.StartAsync();
        using HttpResponseMessage response = await admin.Client.PostAsJsonAsync(McpTestRoute,
            new { name = "draft", url, type, protocolVersion = version });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task McpTest_RequiresAuthenticationBeforeContactingServer()
    {
        await using McpTestServer server = await McpTestServer.StartAsync();
        await using McpAdminHost admin = await McpAdminHost.StartAsync();
        admin.Client.DefaultRequestHeaders.Remove("X-Test-Tenant");
        using HttpResponseMessage response = await admin.Client.PostAsJsonAsync(McpTestRoute,
            new McpServerConfig { Url = server.Url() });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(server.Methods);
    }

    [Fact]
    public async Task McpTest_TimeoutCancelsOutboundRequestAndReturnsSafeFailure()
    {
        await using McpTestServer server = await McpTestServer.StartAsync();
        await using McpAdminHost admin = await McpAdminHost.StartAsync(timeoutSeconds: 2);
        var stopwatch = Stopwatch.StartNew();
        McpConnectionTestResult result = await admin.TestAsync(new McpServerConfig { Url = server.BaseUrl + "/stall" });
        Assert.False(result.Success);
        Assert.False(result.Connected);
        Assert.Contains("timed out", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.InRange(result.LatencyMs, 1800, 8000);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10));
        await server.StalledRequestCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task McpTest_RequestCancellationReachesOutboundConnection()
    {
        await using McpTestServer server = await McpTestServer.StartAsync();
        await using McpAdminHost admin = await McpAdminHost.StartAsync();
        using var cancellation = new CancellationTokenSource();
        Task<HttpResponseMessage> request = admin.Client.PostAsJsonAsync(McpTestRoute,
            new McpServerConfig { Url = server.BaseUrl + "/stall" }, cancellation.Token);
        await server.StalledRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { using var _ = await request; });
        await server.StalledRequestCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task McpTest_SessionCleanupUsesTheSameDeadline()
    {
        await using McpTestServer server = await McpTestServer.StartAsync(stallCleanup: true);
        await using McpAdminHost admin = await McpAdminHost.StartAsync(timeoutSeconds: 2);
        var stopwatch = Stopwatch.StartNew();
        McpConnectionTestResult result = await admin.TestAsync(new McpServerConfig { Url = server.Url() });
        Assert.True(result.Connected);
        Assert.InRange(result.LatencyMs, 0, 8000);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10));
        Assert.True(server.StalledRequestStarted.Task.IsCompleted);
        await server.StalledRequestCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData("mcp.server")]
    [InlineData("my server")]
    [InlineData("天气服务")]
    [InlineData("local-tools\n")]
    [InlineData("openagent")]
    [InlineData("openagent-docs")]
    [InlineData("012345678901234567890123456789012")]
    public async Task McpSave_RejectsNamesTheHarnessWouldRewriteOrReserve(string name)
    {
        await using McpAdminHost admin = await McpAdminHost.StartAsync();

        using HttpResponseMessage response = await admin.Client.PutAsJsonAsync(
            $"/api/v1/admin/mcp/{Uri.EscapeDataString(name)}", new McpServerConfig { Name = name, Url = "https://example.test/mcp" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("local-tools")]
    [InlineData("My_MCP-2")]
    public async Task McpSave_AcceptsNamesEveryHarnessKeepsUnchanged(string name)
    {
        await using McpAdminHost admin = await McpAdminHost.StartAsync();
        admin.Repository.Setup(repository => repository.SaveAsync("tenant-a", It.IsAny<McpServerConfig>(), It.IsAny<McpServerConfig?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        McpServerConfig saved = await admin.SaveAsync(name);

        Assert.Equal(name, saved.Name);
        Assert.Equal([], saved.AgentIds);
        admin.Repository.Verify(repository => repository.SaveAsync("tenant-a",
            It.Is<McpServerConfig>(server => server.Name == name && server.Url == "https://example.test/mcp"), null, It.IsAny<CancellationToken>()), Times.Once);
        admin.Repository.Verify(repository => repository.GetCurrentAsync("tenant-a", name, It.IsAny<CancellationToken>()), Times.Once);
        admin.Repository.Verify(repository => repository.ListAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ToolTest_RequiresMatchingApprovalNeverReturnsOutputAndCannotReplay(bool collisionAfterApproval)
    {
        bool duplicate = false;
        await using McpTestServer server = await McpTestServer.StartAsync(
            (_, _) => ValueTask.FromResult(new ListToolsResult
            {
                Tools = duplicate ? [CatalogTool("search_docs"), CatalogTool("search.docs")] : [CatalogTool("search_docs")]
            }), enableCall: true);
        var bound = new AgentConfigEntity { AgentId = "a", TenantId = "tenant-a", Config = new() { Mcp = new() { EnabledServerIds = ["docs"] } } };
        var auth = new Mock<IAgentAuthorizationService>();
        var approvals = new Mock<IToolApprovalStore>();
        ToolApprovalRecord? saved = null;
        approvals.Setup(a => a.CreateAsync(It.IsAny<ToolApprovalRecord>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ToolApprovalRecord record, CancellationToken _) => saved = record);
        approvals.Setup(a => a.GetAsync("tenant-a", It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => saved);
        approvals.SetupSequence(a => a.TransitionAsync("tenant-a", It.IsAny<string>(), ToolApprovalState.Pending,
            ToolApprovalState.Approved, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => saved! with { State = ToolApprovalState.Approved }).ReturnsAsync((ToolApprovalRecord?)null);
        await using McpAdminHost admin = await McpAdminHost.StartAsync(services =>
        {
            services.AddSingleton<IMcpTrialAuthorization>(new McpTrialAuthorization(auth.Object));
            services.AddSingleton(approvals.Object);
        });
        admin.Agents.Setup(a => a.GetAsync("tenant-a", "a", It.IsAny<CancellationToken>())).ReturnsAsync(bound);
        admin.Agents.Setup(a => a.ListAsync("tenant-a", It.IsAny<CancellationToken>())).ReturnsAsync([bound, new() { TenantId = "other" }]);
        admin.Repository.Setup(r => r.GetCurrentAsync("tenant-a", "docs", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new McpServerConfig { Name = "docs", Url = server.Url(), AgentIds = ["a", "hidden"] });
        const string path = "/api/v1/admin/mcp/docs/tools";
        var catalog = await admin.Client.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal("a", Assert.Single(catalog.GetProperty("agents").EnumerateArray()).GetProperty("agentId").GetString());
        object Input(string? approvalId = null, string query = "sample") =>
            new { name = "search_docs", agentId = "a", arguments = new { query }, approvalId, confirm = approvalId is null ? (bool?)null : true };
        Task<HttpResponseMessage> Send(object body) => admin.Client.PostAsJsonAsync(path + "/test", body);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(Input())).StatusCode);
        auth.Setup(a => a.IsAuthorizedAsync(It.IsAny<AgentAuthorizationRequest>(), It.IsAny<IAgentUserContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        duplicate = true;
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(Input())).StatusCode);
        Assert.Null(saved);
        duplicate = false;
        (await Send(Input())).EnsureSuccessStatusCode();
        Assert.NotNull(saved);
        Assert.DoesNotContain("sample", saved.PreviewJson);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(Input(saved.ApprovalId, "changed"))).StatusCode);
        Assert.DoesNotContain("tools/call", server.Methods);
        duplicate = collisionAfterApproval;
        using var result = await Send(Input(saved.ApprovalId));
        string payload = await result.EnsureSuccessStatusCode().Content.ReadAsStringAsync();
        Assert.Equal(!collisionAfterApproval, JsonSerializer.Deserialize<JsonElement>(payload).GetProperty("success").GetBoolean());
        Assert.DoesNotContain(RemoteSecret, payload);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(Input(saved.ApprovalId))).StatusCode);
        Assert.Equal(collisionAfterApproval ? 0 : 1, server.Methods.Count(method => method == "tools/call"));
        admin.Repository.Verify(r => r.GetCurrentAsync("tenant-a", "docs", It.IsAny<CancellationToken>()), Times.Exactly(7));
    }

    [Fact]
    public void ToolPolicy_RejectsNormalizationCollisionsAndStripsSecrets()
    {
        McpServerConfig profile = new() { Name = "docs" };
        Assert.False(McpToolEndpoints.Supported(profile, "a_b", [new() { Name = "a.b" }, new() { Name = "a_b" }]));
        Assert.False(McpToolEndpoints.Supported(profile, "a_b", [new() { Name = "a.b" }]));
        Assert.True(McpToolEndpoints.Supported(profile, "a_b", [new() { Name = "a_b" }]));
        var schema = McpToolEndpoints.Schema(Schema("""{"type":"object","properties":{"password":{"type":"string","default":"secret"}}}"""));
        Assert.DoesNotContain("secret", schema!.ToJsonString());
    }

    [Fact]
    public async Task ToolList_FollowsOwnershipAndTheCallersAgentPermissions()
    {
        await using McpTestServer server = await McpTestServer.StartAsync();
        var legacy = new AgentConfigEntity { AgentId = "legacy", TenantId = "tenant-a", Config = new() { Mcp = new() { EnabledServerIds = ["bound"] } } };
        var plain = new AgentConfigEntity { AgentId = "plain", TenantId = "tenant-a", Config = new() };
        var denied = new AgentConfigEntity { AgentId = "denied", TenantId = "tenant-a", Config = new() };
        McpServerConfig[] profiles =
        [
            new() { Name = "shared", Url = server.Url(), AgentIds = [], IsClassified = true },
            new() { Name = "bound", Url = server.Url() },
            new() { Name = "hidden", Url = server.Url(), AgentIds = ["denied"], IsClassified = true },
            new() { Name = "limited", Url = server.Url(), AgentIds = ["legacy", "denied"], IsClassified = true },
        ];
        await using McpAdminHost admin = await McpAdminHost.StartAsync(services =>
            services.AddSingleton<IRoleAccessStore>(new DenyingRoleAccessStore(["denied"])));
        admin.Agents.Setup(a => a.ListAsync("tenant-a", It.IsAny<CancellationToken>())).ReturnsAsync([legacy, plain, denied]);
        foreach (var profile in profiles)
            admin.Repository.Setup(r => r.GetCurrentAsync("tenant-a", profile.Name, It.IsAny<CancellationToken>())).ReturnsAsync(profile);

        async Task<string[]> ListedAgentsAsync(string id) => (await admin.Client.GetFromJsonAsync<JsonElement>($"/api/v1/admin/mcp/{id}/tools"))!
            .GetProperty("agents").EnumerateArray().Select(item => item.GetProperty("agentId").GetString()!).ToArray();

        // 通用 server 对所有有权限的 Agent 开放；未归类的沿用旧绑定；无权限的 Agent 不出现。
        Assert.Equal(new[] { "legacy", "plain" }, await ListedAgentsAsync("shared"));
        Assert.Equal(new[] { "legacy" }, await ListedAgentsAsync("bound"));
        Assert.Equal(new[] { "legacy" }, await ListedAgentsAsync("limited"));
        var scoped = await admin.Client.GetFromJsonAsync<JsonElement>("/api/v1/admin/mcp/shared/tools?agentId=plain");
        Assert.Equal("plain", Assert.Single(scoped.GetProperty("agents").EnumerateArray()).GetProperty("agentId").GetString());
        // 归属的 Agent 全部无权限时与不存在同样返回 404。
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Client.GetAsync("/api/v1/admin/mcp/hidden/tools")).StatusCode);
        admin.Repository.Verify(r => r.GetCurrentAsync("tenant-a", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(5));
    }

    [Fact]
    public async Task ToolTrial_RejectsUnlistedAgentsAndProtectsSharedPolicyBeforeMakingAnyCall()
    {
        await using var server = await McpTestServer.StartAsync();
        await using McpAdminHost admin = await McpAdminHost.StartAsync(services =>
        {
            services.AddSingleton(new Mock<IMcpTrialAuthorization>(MockBehavior.Strict).Object);
            services.AddSingleton(new Mock<IToolApprovalStore>(MockBehavior.Strict).Object);
        });
        var a = new AgentConfigEntity { AgentId = "alpha", TenantId = "tenant-a" };
        var b = new AgentConfigEntity { AgentId = "beta", TenantId = "tenant-a" };
        admin.Agents.Setup(x => x.ListAsync("tenant-a", It.IsAny<CancellationToken>())).ReturnsAsync([a, b]);
        admin.Agents.Setup(x => x.GetAsync("tenant-a", "beta", It.IsAny<CancellationToken>())).ReturnsAsync(b);
        var profile = new McpServerConfig { Name = "docs", Url = server.Url(), AgentIds = ["alpha"] };
        admin.Repository.Setup(x => x.GetCurrentAsync("tenant-a", "docs", It.IsAny<CancellationToken>())).ReturnsAsync(profile);
        const string tools = "/api/v1/admin/mcp/docs/tools";
        using var trial = await admin.Client.PostAsJsonAsync(tools + "/test",
            new { name = "search", agentId = "beta", arguments = new { query = "sample" } });
        Assert.Equal(HttpStatusCode.NotFound, trial.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Client.GetAsync(tools + "?agentId=beta")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Client.PutAsJsonAsync(tools + "?agentId=beta",
            new { name = "search", enabled = false })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await admin.Client.PostAsJsonAsync(McpTestRoute + "?agentId=beta", profile)).StatusCode);
        profile.AgentIds.Add("beta");
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.Client.PutAsJsonAsync(tools + "?agentId=beta",
            new { name = "search", enabled = false })).StatusCode);
        Assert.Empty(server.Requests);
        var available = await admin.Client.GetFromJsonAsync<JsonElement>(tools);
        Assert.Equal(["alpha", "beta"], available.GetProperty("agents").EnumerateArray()
            .Select(item => item.GetProperty("agentId").GetString()));
        (await admin.Client.PostAsJsonAsync(McpTestRoute + "?agentId=beta", profile)).EnsureSuccessStatusCode();
        Assert.NotEmpty(server.Requests);
        admin.Repository.Verify(r => r.GetCurrentAsync("tenant-a", "docs", It.IsAny<CancellationToken>()), Times.Exactly(7));
    }

    [Fact]
    public async Task ToolTrial_AcceptsAnAgentWithoutLegacyBindingOnAGenericServer()
    {
        await using McpAdminHost admin = await McpAdminHost.StartAsync(services =>
        {
            services.AddSingleton<IMcpTrialAuthorization>(new McpTrialAuthorization(new Mock<IAgentAuthorizationService>().Object));
            services.AddSingleton(new Mock<IToolApprovalStore>().Object);
        });
        var plain = new AgentConfigEntity { AgentId = "plain", TenantId = "tenant-a", Config = new() };
        admin.Agents.Setup(a => a.ListAsync("tenant-a", It.IsAny<CancellationToken>())).ReturnsAsync([plain]);
        admin.Agents.Setup(a => a.GetAsync("tenant-a", "plain", It.IsAny<CancellationToken>())).ReturnsAsync(plain);
        admin.Repository.Setup(r => r.GetCurrentAsync("tenant-a", "shared", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new McpServerConfig { Name = "shared", Url = "https://example.test/mcp", AgentIds = [], IsClassified = true });

        using HttpResponseMessage response = await admin.Client.PostAsJsonAsync("/api/v1/admin/mcp/shared/tools/test",
            new { name = "search", agentId = "plain", arguments = new { query = "sample" } });

        // 没有旧绑定的 Agent 也能试用通用 server：请求走到授权检查，未授权是 403 而不是 404。
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        admin.Repository.Verify(r => r.GetCurrentAsync("tenant-a", "shared", It.IsAny<CancellationToken>()), Times.Once);
    }

    private static Tool CatalogTool(string name = "search") => new()
    {
        Name = name, Title = "Search title", Description = "Search the catalog",
        InputSchema = Schema("""
            {"type":"object","required":["query"],"properties":{"query":{"type":"string"},"options":{"type":"object","required":["limit"],"properties":{"limit":{"type":"integer"}}}}}
            """),
        OutputSchema = Schema("""
            {"type":"object","required":["items"],"properties":{"items":{"type":"array","items":{"type":"string"}}}}
            """)
    };

    private static JsonElement Schema(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private sealed class McpAdminHost(
        WebApplication app,
        HttpClient client,
        Mock<IMcpConfigRepository> repository,
        Mock<IAgentConfigRepository> agents) : IAsyncDisposable
    {
        internal HttpClient Client { get; } = client;
        internal Mock<IMcpConfigRepository> Repository { get; } = repository;
        // 归属判定与端点共用同一个 Agent 目录，测试里按需补充 Setup。
        internal Mock<IAgentConfigRepository> Agents { get; } = agents;

        internal static async Task<McpAdminHost> StartAsync(Action<IServiceCollection>? configure = null, int? timeoutSeconds = null)
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            if (timeoutSeconds is { } configuredSeconds)
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Mcp:ConnectionTestTimeoutSeconds"] = configuredSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
                });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var repository = new Mock<IMcpConfigRepository>(MockBehavior.Strict);
            // 归属与连接诊断必须读取当前定义，不接受其他实例残留的读缓存。
            repository.Setup(value => value.GetCurrentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, string _, CancellationToken _) => (McpServerConfig?)null);
            repository.Setup(value => value.ListAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, CancellationToken _) => (IReadOnlyList<McpServerConfig>)[]);
            var agents = new Mock<IAgentConfigRepository>();
            agents.Setup(value => value.ListAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            var roles = new Mock<IRoleAccessStore>();
            roles.Setup(value => value.FindDeniedAgentsAsync(
                    It.IsAny<string>(), It.IsAny<SsoIdentity?>(), It.IsAny<string[]>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            builder.Services.AddSingleton(new ResourceOwnership(
                agents.Object, repository.Object, new InMemorySkillCatalogStore()));
            builder.Services.AddSingleton(repository.Object);
            builder.Services.AddSingleton(agents.Object);
            builder.Services.AddSingleton(roles.Object);
            configure?.Invoke(builder.Services);
            builder.Services.AddAuthentication("Test")
                .AddScheme<AuthenticationSchemeOptions, TenantAuthenticationHandler>("Test", _ => { });
            builder.Services.AddAuthorization();
            WebApplication app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseMiddleware<AgentUserContextMiddleware>();
            app.MapConfigurationEndpoints();
            await app.StartAsync();
            var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.Add("X-Test-Tenant", "tenant-a");
            return new McpAdminHost(app, client, repository, agents);
        }

        internal async Task<McpServerConfig> SaveAsync(string name)
        {
            using HttpResponseMessage response = await Client.PutAsJsonAsync(
                $"/api/v1/admin/mcp/{Uri.EscapeDataString(name)}", new McpServerConfig { Name = name, Url = "https://example.test/mcp" });
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<McpServerConfig>())!;
        }

        internal async Task<McpConnectionTestResult> TestAsync(McpServerConfig config)
        {
            using HttpResponseMessage response = await Client.PostAsJsonAsync(McpTestRoute, config);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<McpConnectionTestResult>())!;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.DisposeAsync();
            Repository.VerifyNoOtherCalls();
        }
    }

    private sealed class McpTestServer(WebApplication app) : IAsyncDisposable
    {
        internal string BaseUrl => app.Urls.Single();
        internal ConcurrentQueue<string> Credentials { get; } = new();
        internal ConcurrentQueue<string> Methods { get; } = new();
        internal ConcurrentQueue<string> RequestedVersions { get; } = new();
        internal ConcurrentQueue<string> Requests { get; } = new();
        internal TaskCompletionSource StalledRequestStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource StalledRequestCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string Url(McpServerType type = McpServerType.Http) => BaseUrl + (type == McpServerType.SSE ? "/mcp/sse" : "/mcp");

        internal static async Task<McpTestServer> StartAsync(
            Func<string?, CancellationToken, ValueTask<ListToolsResult>>? list = null, bool stallCleanup = false, bool enableCall = false)
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            IMcpServerBuilder mcp = builder.Services.AddMcpServer(options =>
                options.ServerInfo = new() { Name = "Catalog test server", Version = "2.3.4" })
#pragma warning disable MCP9004 // Legacy SSE compatibility is exercised only against this isolated loopback test server.
                .WithHttpTransport(options => options.EnableLegacySse = true);
#pragma warning restore MCP9004
            if (enableCall)
                mcp.WithCallToolHandler((_, _) => ValueTask.FromResult(new CallToolResult
                {
                    Content = [new TextContentBlock { Text = RemoteSecret }]
                }));
            if (list is not null)
                mcp.WithListToolsHandler((request, ct) => list(request.Params?.Cursor, ct));
            WebApplication app = builder.Build();
            var server = new McpTestServer(app);
            app.Use(async (context, next) =>
            {
                server.Credentials.Enqueue(context.Request.Headers.Authorization.FirstOrDefault()
                    ?? context.Request.Headers["X-API-Key"].ToString());
                server.Requests.Enqueue($"{context.Request.Method} {context.Request.Path}");
                if (stallCleanup && context.Request.Method == "DELETE" && context.Request.Path == "/mcp")
                {
                    await server.WaitForCancellationAsync(context);
                    return;
                }
                if (context.Request.Method == "POST" && context.Request.Path.StartsWithSegments("/mcp"))
                {
                    context.Request.EnableBuffering();
                    using JsonDocument request = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
                    if (request.RootElement.TryGetProperty("method", out JsonElement method))
                    {
                        server.Methods.Enqueue(method.GetString()!);
                        if (method.GetString() == "initialize")
                            server.RequestedVersions.Enqueue(request.RootElement.GetProperty("params").GetProperty("protocolVersion").GetString()!);
                    }
                    context.Request.Body.Position = 0;
                }
                await next();
            });
            app.MapMcp("/mcp");
            app.MapPost("/denied", () => Results.Text(RemoteSecret, statusCode: 401));
            app.MapPost("/stall", (HttpContext context) => server.WaitForCancellationAsync(context));
            await app.StartAsync();
            return server;
        }

        private async Task WaitForCancellationAsync(HttpContext context)
        {
            StalledRequestStarted.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted); }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                StalledRequestCancelled.TrySetResult();
            }
        }

        public ValueTask DisposeAsync() => app.DisposeAsync();
    }
}
