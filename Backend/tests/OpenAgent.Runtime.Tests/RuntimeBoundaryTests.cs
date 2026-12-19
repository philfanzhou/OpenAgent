using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenAgent.Contracts.Security;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Runtime.Acp.Protocol;
using OpenAgent.Runtime.OpenCode;
using Xunit;

namespace OpenAgent.Runtime.Tests;

public sealed class RuntimeBoundaryTests
{
    private static TurnContext BridgeTurn(string conversation, string user, string agent) =>
        new() { TenantId = "t", ConversationId = conversation, UserId = user, AgentId = agent, TraceId = "trace" };

    [Fact]
    public async Task Runtime_DisabledProviderFailsBeforeAnyProcessStarts()
    {
        ServiceCollection services = new();
        services.AddOpenCodeRuntime(new ConfigurationBuilder().Build());
        // 桥/保活池单例只实现 IAsyncDisposable；容器必须异步释放。
        await using ServiceProvider provider = services.BuildServiceProvider();
        RuntimeInvocation invocation = new(new AgentRuntimeProfile
        {
            AgentId = "agent", Config = new(), Model = new(),
            Runtime = new RuntimeProfile { Provider = "ClaudeCode", Name = "disabled", Id = "disabled" }
        }, new TurnContext { TenantId = "tenant", UserId = "user", ConversationId = "c", TraceId = "t" }, "", [new("user", "hello")], []);
        IAgentRuntimeDriver driver = provider.GetRequiredService<IAgentRuntimeDriver>();
        AgentException error = await Assert.ThrowsAsync<AgentException>(async () =>
        {
            await foreach (AgentStreamEvent item in driver.RunAsync(invocation)) { }
        });
        Assert.Equal(AgentErrorCode.InvalidRequest, error.ErrorCode);
    }

    [Fact]
    public void Launch_UsesIsolatedEnvironmentAndDenyByDefaultToolPolicy()
    {
        string root = Path.Combine(Path.GetTempPath(), "acp-launch-" + Guid.NewGuid().ToString("N"));
        try
        {
            RuntimeInvocation request = new(new AgentRuntimeProfile
            {
                AgentId = "agent",
                Config = new AgentConfig(),
                Model = new LlmConfig { ModelId = "chosen", ApiKey = "selected-secret", Endpoint = "https://example.test/v1", ContextTokens = 100000 }
            }, new TurnContext { TenantId = "tenant", ConversationId = "c", UserId = "u", TraceId = "t" }, "平台指令 {file:/must-not-read} {env:PATH}", [new("user", "hello")], []);
            var launch = OpenCodeProcess.Create(new OpenCodeLaunchSpec("opencode", ["acp"]), request, [], root);
            Assert.Equal(Acp.Processes.AcpEnvironmentMode.AllowList, launch.EnvironmentMode);
            Assert.Equal("selected-secret", launch.Environment!["OPENAGENT_MODEL_API_KEY"]);
            Assert.DoesNotContain("selected-secret", launch.Environment["OPENCODE_CONFIG_CONTENT"]);
            Assert.DoesNotContain("{file:", launch.Environment["OPENCODE_CONFIG_CONTENT"]);
            Assert.DoesNotContain("{env:PATH}", launch.Environment["OPENCODE_CONFIG_CONTENT"]);
            Assert.Contains("{env:OPENAGENT_MODEL_API_KEY}", launch.Environment["OPENCODE_CONFIG_CONTENT"]);
            Assert.StartsWith(root, launch.Environment["HOME"]);
            Assert.Equal(launch.Environment["HOME"], launch.Environment["USERPROFILE"]);
            Assert.Equal(launch.Environment["TMPDIR"], launch.Environment["TEMP"]);
            foreach (string variable in new[] { "APPDATA", "LOCALAPPDATA", "TMP", "TEMP", "TMPDIR", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CACHE_HOME" })
            {
                Assert.StartsWith(root + Path.DirectorySeparatorChar, launch.Environment[variable]);
                Assert.True(Directory.Exists(launch.Environment[variable]));
            }
            foreach (string variable in new[] { "OPENCODE_DISABLE_EXTERNAL_SKILLS", "OPENCODE_DISABLE_CLAUDE_CODE", "OPENCODE_DISABLE_PROJECT_CONFIG", "OPENCODE_DISABLE_DEFAULT_PLUGINS", "OPENCODE_DISABLE_MODELS_FETCH", "OPENCODE_DISABLE_LSP_DOWNLOAD" })
            {
                Assert.Equal("true", launch.Environment[variable]);
            }
            Assert.False(launch.Environment.ContainsKey("OPENCODE_TEST_HOME"));
            // PATHEXT/COMSPEC 属于可执行解析基础变量，随白名单传入；商店别名目录从子 PATH 剔除。
            if (Environment.GetEnvironmentVariable("PATHEXT") is { } pathExt)
            {
                Assert.Equal(pathExt, launch.Environment["PATHEXT"]);
            }
            Assert.DoesNotContain("Microsoft\\WindowsApps", launch.Environment["PATH"], StringComparison.OrdinalIgnoreCase);
            using JsonDocument config = JsonDocument.Parse(launch.Environment["OPENCODE_CONFIG_CONTENT"]);
            Assert.Equal("deny", config.RootElement.GetProperty("permission").GetProperty("*").GetString());
            Assert.Equal("allow", config.RootElement.GetProperty("permission").GetProperty("openagent_*").GetString());
            Assert.Equal("openagent/chosen", config.RootElement.GetProperty("model").GetString());
            Assert.False(config.RootElement.GetProperty("agent").GetProperty("openagent").TryGetProperty("prompt", out _));
            string instructionsPath = Assert.Single(config.RootElement.GetProperty("instructions").EnumerateArray()).GetString()!;
            Assert.Equal(request.Instructions, File.ReadAllText(instructionsPath));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Launch_SeedsConfigDependencyStubsInBothConfigDirectories()
    {
        string root = Path.Combine(Path.GetTempPath(), "acp-launch-" + Guid.NewGuid().ToString("N"));
        try
        {
            RuntimeInvocation request = new(new AgentRuntimeProfile
            {
                AgentId = "agent",
                Config = new AgentConfig(),
                Model = new LlmConfig { ModelId = "chosen", ApiKey = "selected-secret", Endpoint = "https://example.test/v1", ContextTokens = 100000 }
            }, new TurnContext { TenantId = "tenant", ConversationId = "c", UserId = "u", TraceId = "t" }, "", [new("user", "hello")], []);
            var launch = OpenCodeProcess.Create(new OpenCodeLaunchSpec("opencode", ["acp"]), request, [], root);
            // OpenCode 对 XDG 配置目录和 OPENCODE_CONFIG_DIR 各做一次后台依赖安装，两处都要预置空壳。
            foreach (string directory in new[]
                     {
                         Path.Combine(launch.Environment!["XDG_CONFIG_HOME"], "opencode"), launch.Environment["OPENCODE_CONFIG_DIR"]
                     })
            {
                Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(directory, "node_modules")));
                using JsonDocument lockFile = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "package-lock.json")));
                Assert.True(lockFile.RootElement.GetProperty("packages").GetProperty("").GetProperty("dependencies")
                    .TryGetProperty(OpenCodeConfigDependencies.PackageName, out _));
            }
            Assert.Empty(Directory.GetDirectories(root, "@opencode-ai", SearchOption.AllDirectories));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Launch_PassesThroughNodeTlsOverridesOnlyWhenHostSetsThem()
    {
        string root = Path.Combine(Path.GetTempPath(), "acp-launch-" + Guid.NewGuid().ToString("N"));
        string? previous = Environment.GetEnvironmentVariable("NODE_TLS_REJECT_UNAUTHORIZED");
        try
        {
            RuntimeInvocation request = new(new AgentRuntimeProfile
            {
                AgentId = "agent",
                Config = new AgentConfig(),
                Model = new LlmConfig { ModelId = "chosen", ApiKey = "selected-secret", Endpoint = "https://example.test/v1", ContextTokens = 100000 }
            }, new TurnContext { TenantId = "tenant", ConversationId = "c", UserId = "u", TraceId = "t" }, "", [new("user", "hello")], []);
            Environment.SetEnvironmentVariable("NODE_TLS_REJECT_UNAUTHORIZED", null);
            var withoutOverride = OpenCodeProcess.Create(new OpenCodeLaunchSpec("opencode", ["acp"]), request, [], root);
            Assert.False(withoutOverride.Environment!.ContainsKey("NODE_TLS_REJECT_UNAUTHORIZED"));

            Environment.SetEnvironmentVariable("NODE_TLS_REJECT_UNAUTHORIZED", "0");
            var withOverride = OpenCodeProcess.Create(new OpenCodeLaunchSpec("opencode", ["acp"]), request, [], root);
            Assert.Equal("0", withOverride.Environment!["NODE_TLS_REJECT_UNAUTHORIZED"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("NODE_TLS_REJECT_UNAUTHORIZED", previous);
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Launch_PassesThroughJavaScriptCoreTuningOnlyWhenHostSetsThem()
    {
        string root = Path.Combine(Path.GetTempPath(), "acp-launch-" + Guid.NewGuid().ToString("N"));
        // 上游不认识的选项不会改变引擎行为，只用来验证按前缀透传，避免影响并行运行的其他用例。
        const string name = "BUN_JSC_OpenAgentProbe";
        string? previous = Environment.GetEnvironmentVariable(name);
        try
        {
            RuntimeInvocation request = new(new AgentRuntimeProfile
            {
                AgentId = "agent",
                Config = new AgentConfig(),
                Model = new LlmConfig { ModelId = "chosen", ApiKey = "selected-secret", Endpoint = "https://example.test/v1", ContextTokens = 100000 }
            }, new TurnContext { TenantId = "tenant", ConversationId = "c", UserId = "u", TraceId = "t" }, "", [new("user", "hello")], []);
            OpenCodeLaunchSpec launch = new("opencode", ["acp"]);
            Environment.SetEnvironmentVariable(name, null);
            var withoutTuning = OpenCodeProcess.Create(launch, request, [], root);
            Assert.False(withoutTuning.Environment!.ContainsKey(name));
            string identity = OpenCodeProcess.Identity(launch, request, []);

            Environment.SetEnvironmentVariable(name, "1");
            var withTuning = OpenCodeProcess.Create(launch, request, [], root);
            Assert.Equal("1", withTuning.Environment![name]);
            // 运行时参数参与复用身份：改动后不会复用按旧参数启动的空闲进程。
            Assert.NotEqual(identity, OpenCodeProcess.Identity(launch, request, []));
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, previous);
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Launch_HostAllowedNativeToolsArePermittedWhileOthersStayDenied()
    {
        string root = Path.Combine(Path.GetTempPath(), "acp-launch-" + Guid.NewGuid().ToString("N"));
        try
        {
            RuntimeInvocation request = new(new AgentRuntimeProfile
            {
                AgentId = "agent",
                Config = new AgentConfig(),
                Model = new LlmConfig { ModelId = "chosen", ApiKey = "key", Endpoint = "https://example.test/v1", ContextTokens = 100000 }
            }, new TurnContext { TenantId = "tenant", ConversationId = "c", UserId = "u", TraceId = "t" }, "", [new("user", "hello")], []);
            var launch = OpenCodeProcess.Create(new OpenCodeLaunchSpec("opencode", ["acp"]), request, ["read", "edit", "write"], root);
            Assert.NotNull(launch.Environment);
            using JsonDocument config = JsonDocument.Parse(launch.Environment["OPENCODE_CONFIG_CONTENT"]);
            JsonElement permission = config.RootElement.GetProperty("permission");
            foreach (string tool in new[] { "read", "edit", "write" })
            {
                Assert.Equal("allow", permission.GetProperty(tool).GetString());
            }
            // 白名单只放行列出的原生工具，整体默认拒绝不变。
            Assert.Equal("deny", permission.GetProperty("*").GetString());
            Assert.Equal("allow", permission.GetProperty("openagent_*").GetString());
            Assert.Throws<KeyNotFoundException>(() => permission.GetProperty("bash"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(ModelModality.Text)]
    [InlineData(ModelModality.Multimodal)]
    public void Launch_DeclaresModelInputModalitiesFromProfileModality(ModelModality modality)
    {
        string root = Path.Combine(Path.GetTempPath(), "acp-launch-" + Guid.NewGuid().ToString("N"));
        try
        {
            RuntimeInvocation request = new(new AgentRuntimeProfile
            {
                AgentId = "agent",
                Config = new AgentConfig(),
                Model = new LlmConfig { ModelId = "chosen", ApiKey = "key", Endpoint = "https://example.test/v1", ContextTokens = 100000, Modality = modality }
            }, new TurnContext { TenantId = "tenant", ConversationId = "c", UserId = "u", TraceId = "t" }, "", [new("user", "hello")], []);
            var launch = OpenCodeProcess.Create(new OpenCodeLaunchSpec("opencode", ["acp"]), request, [], root);
            using JsonDocument config = JsonDocument.Parse(launch.Environment!["OPENCODE_CONFIG_CONTENT"]);
            JsonElement model = config.RootElement.GetProperty("provider").GetProperty("openagent").GetProperty("models").GetProperty("chosen");
            // OpenCode 只把模型声明过的输入模态发给模型；未声明时 1.x 把自定义模型当作纯文本并丢弃内联图片。
            string[] expectedInput = modality == ModelModality.Multimodal ? ["text", "image"] : ["text"];
            string[] expectedOutput = ["text"];
            Assert.Equal(expectedInput, model.GetProperty("modalities").GetProperty("input").EnumerateArray().Select(item => item.GetString()).ToArray());
            Assert.Equal(expectedOutput, model.GetProperty("modalities").GetProperty("output").EnumerateArray().Select(item => item.GetString()).ToArray());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Launch_McpPermissionsFollowTheToolNamesTheHarnessBuilds()
    {
        string root = Path.Combine(Path.GetTempPath(), "acp-launch-" + Guid.NewGuid().ToString("N"));
        try
        {
            RuntimeInvocation request = new(new AgentRuntimeProfile
            {
                AgentId = "agent",
                Config = new AgentConfig(),
                Model = new LlmConfig { ModelId = "chosen", ApiKey = "key", Endpoint = "https://example.test/v1", ContextTokens = 100000 }
            }, new TurnContext { TenantId = "tenant", ConversationId = "c", UserId = "u", TraceId = "t" }, "", [new("user", "hello")], [],
                McpServers:
                [
                    new("Docs", "https://docs.example.test/mcp", "http"),
                    new("mcp.server", "https://dotted.example.test/mcp", "http"),
                    new("mcp_server", "https://configured.example.test/mcp", "http"),
                    new("天气服务", "https://weather.example.test/mcp", "http"),
                    new("openagent-docs", "https://reserved.example.test/mcp", "http")
                ]);
            var launch = OpenCodeProcess.Create(new OpenCodeLaunchSpec("opencode", ["acp"]), request, [], root);
            Assert.NotNull(launch.Environment);
            using JsonDocument config = JsonDocument.Parse(launch.Environment["OPENCODE_CONFIG_CONTENT"]);
            JsonElement permission = config.RootElement.GetProperty("permission");
            foreach (string server in new[] { "Docs", "mcp_server", "mcp_server-2", "____" })
            {
                Assert.Equal("allow", permission.GetProperty(server + "_*").GetString());
                Assert.Equal("allow", permission.GetProperty("mcp_" + server + "_*").GetString());
            }
            Assert.False(permission.TryGetProperty("docs_*", out _));
            Assert.Throws<KeyNotFoundException>(() => permission.GetProperty("mcp.server_*"));
            Assert.Throws<KeyNotFoundException>(() => permission.GetProperty("天气服务_*"));
            Assert.Throws<KeyNotFoundException>(() => permission.GetProperty("openagent-docs_*"));
            Assert.Equal("deny", permission.GetProperty("*").GetString());
            Assert.Equal("allow", permission.GetProperty("openagent_*").GetString());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void PathFilter_RemovesWindowsStoreAliasDirectoryOnly()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        string alias = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps");
        Assert.Equal("C:\\a;D:\\b", OpenCodeProcess.FilterWindowsStoreAliases("C:\\a;" + alias + ";D:\\b"));
        Assert.Equal("C:\\a;D:\\b", OpenCodeProcess.FilterWindowsStoreAliases("C:\\a;\"" + alias + "\";D:\\b"));
        Assert.Equal("C:\\a;D:\\b", OpenCodeProcess.FilterWindowsStoreAliases("C:\\a;" + alias + "\\;D:\\b"));
        Assert.Equal("C:\\a;D:\\b", OpenCodeProcess.FilterWindowsStoreAliases(
            "C:\\a;%LOCALAPPDATA%\\Microsoft\\WindowsApps;D:\\b"));
        Assert.Equal("C:\\a;D:\\b", OpenCodeProcess.FilterWindowsStoreAliases("C:\\a;D:\\b"));
    }

    [Fact]
    public void Runtime_RejectsNativeToolEntriesThatLookLikeConfigMacros()
    {
        ServiceCollection services = new();
        services.AddOpenCodeRuntime(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenCode:AllowedNativeTools:0"] = "write",
                ["OpenCode:AllowedNativeTools:1"] = "{file:C:/secret}"
            })
            .Build());
        using ServiceProvider provider = services.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<OpenCodeOptions>>().Value);
    }

    [Fact]
    public void Mapper_MergesToolPatchesAndEmitsOnlyOneTerminalResult()
    {
        AcpEventMapper mapper = new("openagent_");
        AgentStreamEvent call = Assert.Single(mapper.Map(new ToolCall("id", "Readable title")
        {
            Name = "openagent_echo",
            RawInput = JsonSerializer.SerializeToElement(new { text = "参数" })
        }));
        Assert.Equal("echo", call.ToolName);
        AgentStreamEvent result = Assert.Single(mapper.Map(new ToolCallUpdate("id")
        {
            Name = "openagent_echo",
            Status = "completed",
            RawOutput = AcpJson.Element("结果")
        }));
        Assert.Equal("echo", result.ToolName);
        Assert.Equal("id", result.ToolCallId);
        Assert.Equal("结果", result.Content);
        Assert.Empty(mapper.Map(new ToolCallUpdate("id") { Status = "completed" }));
        Assert.Empty(mapper.Map(new UsageUpdate(100, 1000)));
        Assert.Empty(mapper.Map(new UsageUpdate(80, 1000)));
        Assert.True(mapper.ContextWindow is { Used: 80, Size: 1000 });
    }

    [Fact]
    public void Mapper_UsesToolContentWhenRawOutputOnlyContainsMetadata()
    {
        AcpEventMapper mapper = new("openagent_");
        _ = Assert.Single(mapper.Map(new ToolCall("id", "Echo") { Name = "openagent_echo" }));
        AgentStreamEvent result = Assert.Single(mapper.Map(new ToolCallUpdate("id")
        {
            Status = "completed",
            Content = new ToolCallContent[] { new ToolContent(new TextContent("tool output")) },
            RawOutput = JsonSerializer.SerializeToElement(new { metadata = new { truncated = false } })
        }));
        Assert.Equal("echo", result.ToolName);
        Assert.Equal("tool output", result.Content);
    }

    [Fact]
    public void Mapper_SessionInfoTitle_EmitsTitleUpdated()
    {
        // OpenCode 在后台生成标题后以 session_info_update 推送；此前这类更新被直接丢弃。
        AcpEventMapper mapper = new("openagent_");
        SessionNotification notification = AcpJson.Read<SessionNotification>(AcpJson.Parse(
            """{"sessionId":"ses_1","update":{"sessionUpdate":"session_info_update","title":"Credential refresh tokens"}}"""));

        AgentStreamEvent titled = Assert.Single(mapper.Map(notification.Update));

        Assert.Equal(AgentStreamEventType.TitleUpdated, titled.Type);
        Assert.Equal("Credential refresh tokens", titled.Title);
        // 未带可用标题的会话信息更新不产生事件。
        Assert.Empty(mapper.Map(new InfoUpdate()));
        Assert.Empty(mapper.Map(new InfoUpdate { Title = Optional<string>.Null }));
        Assert.Empty(mapper.Map(new InfoUpdate { Title = "   " }));
    }

    [Fact]
    public async Task Bridge_RequiresItsOwnBearerTokenAndRevokesAccessOnCancellation()
    {
        int calls = 0;
        using CancellationTokenSource turn = new();
        RuntimeTool tool = new("echo", "echo", """{"type":"object"}""", (arguments, ct) =>
        {
            calls++;
            return Task.FromResult("桥接结果");
        });
        await using RuntimeToolBridge bridge = new();
        await using RuntimeToolLease lease = await bridge.RegisterAsync([tool], turn.Token, BridgeTurn("conv-test", "user-test", "cs-bot"), "tester");
        using HttpClient anonymous = new();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(lease.Server.Url)).StatusCode);
        anonymous.DefaultRequestHeaders.Add("Authorization", "Bearer wrong-token");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(lease.Server.Url)).StatusCode);
        using HttpClient authorized = new();
        authorized.DefaultRequestHeaders.Add("Authorization", Assert.Single(lease.Server.Headers!).Value);
        await using McpClient client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(lease.Server.Url!),
            TransportMode = HttpTransportMode.StreamableHttp
        }, authorized));
        Assert.Equal(["echo"], (await client.ListToolsAsync()).Select(item => item.Name));
        var result = await client.CallToolAsync("echo", new Dictionary<string, object?>());
        Assert.False(result.IsError ?? false);
        Assert.Equal(1, calls);
        turn.Cancel();
        Assert.Equal(HttpStatusCode.Unauthorized, (await authorized.GetAsync(lease.Server.Url)).StatusCode);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Bridge_ServesConcurrentTurnsFromOneEndpointWithIsolatedToolsets()
    {
        RuntimeTool first = new("alpha", "first turn tool", """{"type":"object"}""", (_, _) => Task.FromResult("第一轮结果"));
        RuntimeTool second = new("beta", "second turn tool", """{"type":"object"}""", (_, _) => Task.FromResult("第二轮结果"));
        RuntimeTool failing = new("boom", "throws server paths", """{"type":"object"}""", (_, _) => throw new InvalidOperationException("D:/must-not-leak"));
        await using RuntimeToolBridge bridge = new();
        await using RuntimeToolLease one = await bridge.RegisterAsync([first, failing], CancellationToken.None, BridgeTurn("conv-1", "user-1", "agent-1"), "tester");
        await using RuntimeToolLease two = await bridge.RegisterAsync([second], CancellationToken.None, BridgeTurn("conv-2", "user-2", "agent-2"), "tester");
        // 共享端点：两轮拿到同一 URL，只有 bearer 不同。
        Assert.Equal(one.Server.Url, two.Server.Url);
        Assert.NotEqual(Assert.Single(one.Server.Headers!).Value, Assert.Single(two.Server.Headers!).Value);
        using HttpClient firstClient = new();
        firstClient.DefaultRequestHeaders.Add("Authorization", Assert.Single(one.Server.Headers!).Value);
        using HttpClient secondClient = new();
        secondClient.DefaultRequestHeaders.Add("Authorization", Assert.Single(two.Server.Headers!).Value);
        await using McpClient firstMcp = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(one.Server.Url!),
            TransportMode = HttpTransportMode.StreamableHttp
        }, firstClient));
        await using McpClient secondMcp = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(two.Server.Url!),
            TransportMode = HttpTransportMode.StreamableHttp
        }, secondClient));
        // 各轮只见自己的工具集；交叉调用与回调异常都不泄漏服务端细节。
        Assert.Equal(["alpha", "boom"], (await firstMcp.ListToolsAsync()).Select(item => item.Name).Order());
        Assert.Equal(["beta"], (await secondMcp.ListToolsAsync()).Select(item => item.Name));
        Assert.Equal("第一轮结果", Text(await firstMcp.CallToolAsync("alpha", new Dictionary<string, object?>())));
        Assert.Equal("第二轮结果", Text(await secondMcp.CallToolAsync("beta", new Dictionary<string, object?>())));
        var unknown = await firstMcp.CallToolAsync("beta", new Dictionary<string, object?>());
        Assert.True(unknown.IsError);
        Assert.Equal("Tool not found.", Text(unknown));
        var failure = await firstMcp.CallToolAsync("boom", new Dictionary<string, object?>());
        Assert.True(failure.IsError);
        Assert.Equal("Platform tool execution failed or access was denied.", Text(failure));
        // 释放一轮只吊销该轮 bearer，另一轮不受影响。
        await one.DisposeAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await firstClient.GetAsync(one.Server.Url)).StatusCode);
        Assert.Equal("第二轮结果", Text(await secondMcp.CallToolAsync("beta", new Dictionary<string, object?>())));
    }

    [Fact]
    public async Task Bridge_MountedOnHostServesToolsWithoutExtraListener()
    {
        int calls = 0;
        RuntimeTool tool = new("echo", "echo", """{"type":"object"}""", (_, _) =>
        {
            calls++;
            return Task.FromResult("挂载结果");
        });
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddOpenCodeRuntime(builder.Configuration);
        await using WebApplication app = builder.Build();
        app.MapRuntimeToolBridge();
        await app.StartAsync();
        try
        {
            // 桥端点必须落在主站自己的端口上，而不是另起监听。
            string hostAddress = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            RuntimeToolBridge bridge = app.Services.GetRequiredService<RuntimeToolBridge>();
            using CancellationTokenSource turn = new();
            await using RuntimeToolLease lease = await bridge.RegisterAsync([tool], turn.Token, BridgeTurn("conv-test", "user-test", "cs-bot"), "tester");
            Assert.Equal(hostAddress + RuntimeToolBridge.BridgePath, lease.Server.Url);
            using HttpClient anonymous = new();
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(lease.Server.Url)).StatusCode);
            using HttpClient authorized = new();
            authorized.DefaultRequestHeaders.Add("Authorization", Assert.Single(lease.Server.Headers!).Value);
            await using McpClient client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(lease.Server.Url!),
                TransportMode = HttpTransportMode.StreamableHttp
            }, authorized));
            Assert.Equal(["echo"], (await client.ListToolsAsync()).Select(item => item.Name));
            Assert.Equal("挂载结果", Text(await client.CallToolAsync("echo", new Dictionary<string, object?>())));
            turn.Cancel();
            Assert.Equal(HttpStatusCode.Unauthorized, (await authorized.GetAsync(lease.Server.Url)).StatusCode);
            Assert.Equal(1, calls);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static string Text(CallToolResult result) =>
        string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));
}
