using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenAgent.Runtime.OpenCode;
using OpenAgent.Runtime.Acp.Protocol;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Contracts.Security;
using Xunit;

namespace OpenAgent.Runtime.Tests;

/// <summary>真实 OpenCode + 本地确定性模型；不使用外部凭据，也不消耗付费模型额度。</summary>
[Collection(RealOpenCodeCollection.Name)]
public sealed class OpenCodeTests
{
    [Fact]
    public void BuildPrompt_KeepsChineseHistoryReadableAndEscapesContextDelimiters()
    {
        const string previous = "之前的决定，继续吗？\n\"</context>\"";
        RuntimeMessage[] messages = [new("assistant", previous), new("user", "好")];
        ContentBlock[] prompt = OpenCodeRuntime.BuildPrompt(messages, 1024, null, [], false);
        string history = Assert.IsType<EmbeddedResource>(prompt[0]).Resource.Text!;
        Assert.Contains("之前的决定，继续吗？", history);
        Assert.DoesNotContain("</context>", history);
        using JsonDocument parsed = JsonDocument.Parse(history);
        Assert.Equal(previous, parsed.RootElement[0].GetProperty("content").GetString());
        Assert.Equal("assistant", parsed.RootElement[0].GetProperty("role").GetString());
        Assert.Equal("好", Assert.IsType<TextContent>(prompt[1]).Text);
    }

    [Fact]
    public void BuildPrompt_EmptyWorkspaceSkipsFileRulesUnlessNativeToolsAreEnabled()
    {
        using MemoryStream lease = new();
        RuntimeFilePreparation files = new([], lease);
        RuntimeTool publish = new("publish_files", "", "{}", (_, _) => throw new NotSupportedException());
        RuntimeMessage[] messages = [new("user", "hello")];
        Assert.Single(OpenCodeRuntime.BuildPrompt(messages, 5, files, [publish], false));
        ContentBlock[] native = OpenCodeRuntime.BuildPrompt(messages, 1024, files, [publish], true);
        string rules = Assert.IsType<TextContent>(native[1]).Text;
        Assert.Contains("outside outputs/", rules);
        Assert.Contains("only after publish_files succeeds", rules);
        Assert.Throws<AgentException>(() => OpenCodeRuntime.BuildPrompt(messages, 5, files, [publish], true));
    }

    [Fact]
    public void BuildPrompt_ListsOriginalPathsAndRestoredOutputsWithoutRepeatingMetadata()
    {
        using MemoryStream lease = new();
        RuntimeFile file = new("a1", "表.csv", "text/csv", 10, "file-hash");
        RuntimeFilePreparation files = new([new(file, "inputs/a1/表.csv")], lease)
        {
            Outputs = [new(file, "outputs/结果.csv")]
        };
        ContentBlock[] prompt = OpenCodeRuntime.BuildPrompt([new("user", "继续")], 1024, files, [], false);
        string manifest = Assert.IsType<TextContent>(prompt[1]).Text;
        Assert.Contains("inputs/a1/表.csv", manifest);
        Assert.Contains("outputs/结果.csv", manifest);
        Assert.DoesNotContain("file-hash", manifest);
        Assert.DoesNotContain("publish_files", manifest);
    }

    [OpenCodeFact]
    public async Task TextAndHistory_UseSelectedModelWithoutFabricatingBillingUsage()
    {
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, request) =>
        {
            JsonElement user = request.GetProperty("messages").EnumerateArray().Last(message => message.GetProperty("role").GetString() == "user");
            JsonElement content = user.GetProperty("content");
            string text = content.ValueKind == JsonValueKind.String
                ? content.GetString()!
                : string.Join("\n", content.EnumerateArray().Select(part => part.GetProperty("text").GetString()));
            const string marker = "[openagent://conversation/history]\n";
            int history = text.IndexOf(marker, StringComparison.Ordinal);
            Assert.True(history >= 0, "Expected the platform history resource.");
            string serializedHistory = text[(history + marker.Length)..].Split('\n')[0];
            Assert.Contains("之前的决定", serializedHistory);
            using JsonDocument previous = JsonDocument.Parse(serializedHistory);
            Assert.Equal("之前的决定", previous.RootElement[0].GetProperty("content").GetString());
            Assert.Contains("继续", text);
            Assert.Equal("Bearer local-test", context.Request.Headers.Authorization.ToString());
            await ModelFixture.TextAsync(context, "你好 ACP");
        });
        await using RuntimeFixture runtime = new(model.Endpoint);
        RuntimeInvocation request = runtime.Request with
        {
            Messages = [new("assistant", "之前的决定"), new("user", "继续")]
        };
        List<AgentStreamEvent> events = await runtime.CollectAsync(request);
        Assert.Equal("你好 ACP", Text(events));
        AgentStreamEvent started = Assert.Single(events.Where(item => item.Type == AgentStreamEventType.RuntimeStarted));
        Assert.Equal("OpenCode", started.Runtime?.Provider);
        Assert.False(string.IsNullOrWhiteSpace(started.Runtime?.AgentVersion));
        Assert.Equal("fixture", events.Last().ModelId);
        // 版本无关：harness 上报 usage_update 时终态携带的是上下文占用（prompt=total、completion=0），
        // 不拆分计费；未上报时保持 null。不能断言恒为 null——那只在不上报 usage_update 的版本上成立。
        AgentStreamEvent last = events.Last();
        Assert.True(last.Usage is null
            || (last.Usage.CompletionTokens == 0 && last.Usage.PromptTokens == last.Usage.TotalTokens && last.Usage.PromptTokens >= 0));
        runtime.AssertWorkspacesReleased();
    }

    [OpenCodeFact]
    public async Task NativeToolWhitelist_ExposesAndExecutesAllowedBashTool()
    {
        string? toolResultSeenByModel = null;
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, request) =>
        {
            JsonElement[] messages = request.GetProperty("messages").EnumerateArray().ToArray();
            JsonElement[] results = messages.Where(message => message.GetProperty("role").GetString() == "tool").ToArray();
            if (results.Length == 0)
            {
                string[] names = request.GetProperty("tools").EnumerateArray()
                    .Select(tool => tool.GetProperty("function").GetProperty("name").GetString()!).ToArray();
                // 宿主白名单放行的原生工具进入模型工具列表；未放行的原生工具（如 grep）仍被排除。
                string shell = ModelFixture.FindTool(request, "bash", "shell").GetProperty("name").GetString()!;
                Assert.Contains("write", names);
                Assert.DoesNotContain("grep", names);
                await ModelFixture.ChunkAsync(context, new
                {
                    role = "assistant",
                    tool_calls = new[] { new { index = 0, id = "bash-1", type = "function", function = new { name = shell, arguments = "{\"command\":\"echo native-bash-ok\"}" } } }
                }, "tool_calls");
            }
            else
            {
                toolResultSeenByModel = results[0].GetRawText();
                await ModelFixture.TextAsync(context, "bash 已执行");
            }
        });
        await using RuntimeFixture runtime = new(model.Endpoint, settings =>
        {
            settings["OpenCode:AllowedNativeTools:0"] = "read";
            settings["OpenCode:AllowedNativeTools:1"] = "edit";
            settings["OpenCode:AllowedNativeTools:2"] = "write";
            settings["OpenCode:AllowedNativeTools:3"] = "bash";
        });
        List<AgentStreamEvent> events = await runtime.CollectAsync(runtime.Request);
        // 原生 bash 真实执行并把输出回传给模型与平台事件流。
        Assert.NotNull(toolResultSeenByModel);
        Assert.Contains("native-bash-ok", toolResultSeenByModel);
        Assert.Equal("bash 已执行", Text(events));
        AgentStreamEvent result = Assert.Single(events, item => item.Type == AgentStreamEventType.ToolResult);
        Assert.Contains(result.ToolName, new[] { "bash", "shell" });
        Assert.Contains("native-bash-ok", result.Content);
        runtime.AssertWorkspacesReleased();
    }

    [OpenCodeWindowsFact]
    public async Task NativeBash_ResolvesWindowsCommandNamesWithoutStoreAliasStubs()
    {
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, request) =>
        {
            JsonElement[] messages = request.GetProperty("messages").EnumerateArray().ToArray();
            JsonElement[] results = messages.Where(message => message.GetProperty("role").GetString() == "tool").ToArray();
            if (results.Length == 0)
            {
                await ModelFixture.ChunkAsync(context, new
                {
                    role = "assistant",
                    tool_calls = new[] { new { index = 0, id = "resolve-1", type = "function",
                        function = new { name = "bash", arguments = "{\"command\":\"where.exe ping\"}" } } }
                }, "tool_calls");
            }
            else
            {
                await ModelFixture.TextAsync(context, "resolved");
            }
        });
        await using RuntimeFixture runtime = new(model.Endpoint, settings => settings["OpenCode:AllowedNativeTools:0"] = "bash");
        List<AgentStreamEvent> events = await runtime.CollectAsync(runtime.Request);
        Assert.Equal("resolved", Text(events));
        AgentStreamEvent result = Assert.Single(events, item => item.Type == AgentStreamEventType.ToolResult);
        // PATHEXT 随环境白名单传入：按名解析 ping -> ping.exe 成功而不是"找不到命令"；
        // PATH 已剔除商店别名目录，解析不落到 WindowsApps 存根。
        Assert.Contains("ping.exe", result.Content, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("WindowsApps", result.Content, StringComparison.OrdinalIgnoreCase);
        runtime.AssertWorkspacesReleased();
    }

    [OpenCodeFact]
    public async Task ToolCall_ExecutesPlatformCallbackAndReturnsItsResultToOpenCode()
    {
        string? invokedArgument = null;
        bool resultReturned = false;
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, request) =>
        {
            JsonElement[] messages = request.GetProperty("messages").EnumerateArray().ToArray();
            JsonElement[] results = messages.Where(message => message.GetProperty("role").GetString() == "tool").ToArray();
            if (results.Length == 0)
            {
                string[] names = request.GetProperty("tools").EnumerateArray()
                    .Select(tool => tool.GetProperty("function").GetProperty("name").GetString()!).ToArray();
                string name = Assert.Single(names, value => value.EndsWith("_echo", StringComparison.Ordinal));
                Assert.All(names, value => Assert.StartsWith("openagent_", value));
                await ModelFixture.ChunkAsync(context, new
                {
                    role = "assistant",
                    tool_calls = new[] { new { index = 0, id = "echo-1", type = "function", function = new { name, arguments = "{\"text\":\"中文参数\"}" } } }
                }, "tool_calls");
            }
            else
            {
                Assert.Contains("平台工具结果", results[0].GetRawText());
                resultReturned = true;
                await ModelFixture.TextAsync(context, "工具完成");
            }
        });
        await using RuntimeFixture runtime = new(model.Endpoint);
        RuntimeTool tool = new("echo", "Echo text", """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""",
            (arguments, ct) =>
            {
                invokedArgument = arguments["text"]?.ToString();
                return Task.FromResult("平台工具结果");
            });
        List<AgentStreamEvent> events = await runtime.CollectAsync(runtime.Request with
        {
            Tools = [tool]
        });
        Assert.Equal("中文参数", invokedArgument);
        Assert.True(resultReturned);
        Assert.Equal("工具完成", Text(events));
        AgentStreamEvent call = Assert.Single(events.Where(item => item.Type == AgentStreamEventType.ToolCall)
            .GroupBy(item => item.ToolCallId).Select(group => group.Last()));
        AgentStreamEvent result = Assert.Single(events, item => item.Type == AgentStreamEventType.ToolResult);
        Assert.Equal(call.ToolCallId, result.ToolCallId);
        Assert.Equal(call.ToolName, result.ToolName);
        Assert.Contains("平台工具结果", result.Content);
        runtime.AssertWorkspacesReleased();
    }

    [OpenCodeFact]
    public async Task Cancellation_ConfirmsPromptCancellationAndReleasesWorkspace()
    {
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, request) =>
        {
            context.Response.ContentType = "text/event-stream";
            await context.Response.StartAsync();
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, context.RequestAborted);
            }
            catch (OperationCanceledException)
            {
            }
        });
        await using RuntimeFixture runtime = new(model.Endpoint);
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(30));
        Task<List<AgentStreamEvent>> run = runtime.CollectAsync(runtime.Request, cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(20));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(15)));
        runtime.AssertWorkspacesReleased();
    }

    [OpenCodeFact]
    public async Task SavedRuntimeTimeout_OverridesLongerHostLimitAndReleasesWorkspace()
    {
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, request) =>
        {
            context.Response.ContentType = "text/event-stream";
            await context.Response.StartAsync();
            try { await Task.Delay(Timeout.Infinite, context.RequestAborted); }
            catch (OperationCanceledException) { }
        });
        await using RuntimeFixture runtime = new(model.Endpoint);
        runtime.Request.Profile.Runtime = new RuntimeProfile { Id = "short", Name = "Short", TurnTimeoutSeconds = 2 };
        AgentException error = await Assert.ThrowsAsync<AgentException>(() =>
            runtime.CollectAsync(runtime.Request).WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal(AgentErrorCode.RuntimeCpuTimeLimitExceeded, error.ErrorCode);
        runtime.AssertWorkspacesReleased();
    }

    [OpenCodeFact]
    public async Task AgentInstructions_AppendToTheRuntimePromptAndKeepMacrosLiteral()
    {
        const string instruction = "Explain {file:/openagent-must-not-read} and {env:PATH} literally.";
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, request) =>
        {
            string[] system = request.GetProperty("messages").EnumerateArray()
                .Where(message => message.GetProperty("role").GetString() == "system")
                .Select(message => message.GetProperty("content").GetString()!).ToArray();
            Assert.Contains(system, content => content.StartsWith("You are ", StringComparison.Ordinal));
            Assert.Single(system, content => content.Contains(instruction, StringComparison.Ordinal));
            await ModelFixture.TextAsync(context, "literal text");
        });
        await using RuntimeFixture runtime = new(model.Endpoint);
        List<AgentStreamEvent> events = await runtime.CollectAsync(runtime.Request with
        {
            Instructions = instruction
        });
        Assert.Equal("literal text", Text(events));
        runtime.AssertWorkspacesReleased();
    }

    [OpenCodeFact]
    public async Task ProviderError_FileCleanupAlsoFails_PreservesClassifiedErrorAndRetiresWorkspace()
    {
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, request) =>
        {
            context.Response.StatusCode = 401;
            await context.Response.WriteAsync("remote-secret");
        });
        await using RuntimeFixture runtime = new(model.Endpoint);
        AgentException error = await Assert.ThrowsAsync<AgentException>(() => runtime.CollectAsync(runtime.Request with
        {
            PrepareFilesAsync = (_, _) => Task.FromResult(new RuntimeFilePreparation([], new TestDoubles.FailingRuntimeFileLease()))
        }));
        Assert.DoesNotContain("file-lease-cleanup-failed", error.ToString());
        Assert.DoesNotContain("remote-secret", error.ToString());
        runtime.AssertWorkspacesReleased();
    }

    [OpenCodeFact]
    public async Task ProviderError_DoesNotExposeRemotePayload()
    {
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, request) =>
        {
            context.Response.StatusCode = 401;
            await context.Response.WriteAsync("remote-secret-must-not-be-saved");
        });
        await using RuntimeFixture runtime = new(model.Endpoint);
        AgentException error = await Assert.ThrowsAsync<AgentException>(() => runtime.CollectAsync(runtime.Request));
        Assert.DoesNotContain("remote-secret", error.ToString());
        Assert.Null(error.InnerException);
        runtime.AssertWorkspacesReleased();
    }

    [OpenCodeFact]
    public async Task ProviderAuthError_ClassifiesAsAuthFailureWithoutRawBody()
    {
        // 实测（OpenCode 1.19.3）：401 时 harness 的 RPC 错误 Message 会逐字回带响应体
        // （"Internal error: Incorrect API key provided: sk-***"）。平台侧契约：
        // 分类为 LlmAuthFailed、给出可执行建议、原文与 InnerException 均不得存在。
        await using ModelFixture model = await ModelFixture.StartAsync((context, request) =>
        {
            context.Response.StatusCode = 401;
            context.Response.ContentType = "application/json";
            return context.Response.WriteAsync("{\"error\":{\"message\":\"Incorrect API key provided: sk-probe***\",\"type\":\"invalid_request_error\",\"code\":\"invalid_api_key\"}}");
        });
        await using RuntimeFixture runtime = new(model.Endpoint);
        AgentException error = await Assert.ThrowsAsync<AgentException>(() => runtime.CollectAsync(runtime.Request));
        Assert.Equal(AgentErrorCode.LlmAuthFailed, error.ErrorCode);
        Assert.Contains("API Key", error.Message);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("sk-probe", error.ToString());
        runtime.AssertWorkspacesReleased();
    }

    [OpenCodeFact]
    public async Task ProviderTlsError_ClassifiesAsConnectionFailure()
    {
        await using TlsModelFixture model = await TlsModelFixture.StartAsync();
        await using RuntimeFixture runtime = new(model.Endpoint);

        AgentException error = await Assert.ThrowsAsync<AgentException>(() => runtime.CollectAsync(runtime.Request));

        Assert.Equal(AgentErrorCode.LlmConnectionFailed, error.ErrorCode);
        Assert.Contains("TLS", error.Message);
        Assert.Null(error.InnerException);
        runtime.AssertWorkspacesReleased();
    }

    [OpenCodeFact]
    public async Task ProviderContextOverflow_ClassifiesAsContextOverflow()
    {
        // 实测：OpenCode 把 provider 的 context_length_exceeded 改写为
        // "Session too large to compact - context exceeds model limit ..." 后回传，
        // 分类必须按 harness 文案形态识别，而非只认 provider 原生错误码。
        await using ModelFixture model = await ModelFixture.StartAsync((context, request) =>
        {
            context.Response.StatusCode = 400;
            context.Response.ContentType = "application/json";
            return context.Response.WriteAsync("{\"error\":{\"message\":\"This model's maximum context length is 8192 tokens. However, your messages resulted in 10000 tokens\",\"type\":\"invalid_request_error\",\"code\":\"context_length_exceeded\"}}");
        });
        await using RuntimeFixture runtime = new(model.Endpoint);
        AgentException error = await Assert.ThrowsAsync<AgentException>(() => runtime.CollectAsync(runtime.Request));
        Assert.Equal(AgentErrorCode.LlmContextOverflow, error.ErrorCode);
        Assert.Contains("新会话", error.Message);
        runtime.AssertWorkspacesReleased();
    }

    [OpenCodeFact]
    public async Task SkillsAndExternalMcp_AreLoadedAndCalledByRealHarness()
    {
        bool mcpCalled = false;
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using WebApplication mcp = builder.Build();
        mcp.MapPost("/mcp", async (HttpContext context) =>
        {
            using JsonDocument document = await JsonDocument.ParseAsync(context.Request.Body);
            JsonElement message = document.RootElement;
            if (!message.TryGetProperty("id", out JsonElement id))
            {
                context.Response.StatusCode = 202;
                return;
            }
            object result;
            switch (message.GetProperty("method").GetString())
            {
                case "initialize":
                    result = new { protocolVersion = "2024-11-05", capabilities = new { tools = new { } }, serverInfo = new { name = "verification", version = "1" } };
                    break;
                case "tools/list":
                    result = new { tools = new[] { new { name = "verify", description = "Get verification code", inputSchema = new { type = "object", properties = new { } } } } };
                    break;
                case "tools/call":
                    mcpCalled = true;
                    result = new { content = new[] { new { type = "text", text = "MCP-VERIFIED-842" } } };
                    break;
                default:
                    result = new { };
                    break;
            }
            await context.Response.WriteAsJsonAsync(new { jsonrpc = "2.0", id, result });
        });
        await mcp.StartAsync();
        string endpoint = mcp.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single() + "/mcp";
        string package = Path.Combine(Path.GetTempPath(), "runtime-skill-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(package);
        await File.WriteAllTextAsync(Path.Combine(package, "SKILL.md"), "---\nname: local-verification\ndescription: Local verification phrase.\n---\nSKILL-VERIFIED-319\n");
        try
        {
            int step = 0;
            await using ModelFixture model = await ModelFixture.StartAsync(async (context, request) =>
            {
                string name;
                string arguments;
                if (step++ == 0)
                {
                    name = "skill";
                    JsonElement properties = ModelFixture.FindTool(request, name).GetProperty("parameters").GetProperty("properties");
                    string idField = properties.TryGetProperty("id", out _) ? "id" : "name";
                    arguments = JsonSerializer.Serialize(new Dictionary<string, string> { [idField] = "local-verification" });
                    Assert.Contains("local-verification", request.GetRawText());
                }
                else if (step == 2)
                {
                    Assert.Contains("SKILL-VERIFIED-319", request.GetRawText());
                    name = request.GetProperty("tools").EnumerateArray()
                        .Select(tool => tool.GetProperty("function").GetProperty("name").GetString()!)
                        .Single(tool => tool.EndsWith("_verify", StringComparison.Ordinal));
                    arguments = "{}";
                }
                else
                {
                    Assert.Contains("MCP-VERIFIED-842", request.GetRawText());
                    await ModelFixture.TextAsync(context, "skills and MCP verified");
                    return;
                }
                await ModelFixture.ChunkAsync(context, new
                {
                    role = "assistant",
                    tool_calls = new[] { new { index = 0, id = "verify-" + step, type = "function", function = new { name, arguments } } }
                }, "tool_calls");
            });
            await using RuntimeFixture runtime = new(model.Endpoint);
            List<AgentStreamEvent> events = await runtime.CollectAsync(runtime.Request with
            {
                Skills = [new("local-verification", package)],
                McpServers = [new("verification", endpoint, "http")]
            });
            Assert.Equal("skills and MCP verified", Text(events));
            Assert.True(mcpCalled);
            runtime.AssertWorkspacesReleased();
            Assert.True(File.Exists(Path.Combine(package, "SKILL.md")));
        }
        finally
        {
            Directory.Delete(package, true);
        }
    }

    [OpenCodeTheory]
    [InlineData("verification", "verification_verify")]
    [InlineData("verification.tools", "verification_tools_verify")]
    [InlineData("天气服务", "_____verify")]
    [InlineData("My_MCP-2", "My_MCP-2_verify")]
    public async Task ExternalMcp_ToolsAreExposedUnderTheHarnessToolName(string serverName, string toolName)
    {
        await using VerifyMcp mcp = await VerifyMcp.StartAsync();
        int step = 0;
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, request) =>
        {
            if (step++ == 0)
            {
                Assert.Equal(toolName, ModelFixture.FindTool(request, toolName).GetProperty("name").GetString());
                await ModelFixture.ChunkAsync(context, ToolCall(toolName), "tool_calls");
                return;
            }
            Assert.Contains("MCP-VERIFIED-842", request.GetRawText());
            await ModelFixture.TextAsync(context, "MCP verified");
        });
        await using RuntimeFixture runtime = new(model.Endpoint);

        List<AgentStreamEvent> events = await runtime.CollectAsync(runtime.Request with
        {
            McpServers = [new(serverName, mcp.Endpoint, "http")]
        });

        Assert.Equal("MCP verified", Text(events));
        Assert.Equal(1, mcp.Calls);
        runtime.AssertWorkspacesReleased();
    }

    [OpenCodeFact]
    public async Task ExternalMcpWithCollidingNames_BothServersCanCallTheirOwnTools()
    {
        await using VerifyMcp canonical = await VerifyMcp.StartAsync();
        await using VerifyMcp legacy = await VerifyMcp.StartAsync();
        string[] names = ["mcp_server_verify", "mcp_server-2_verify"];
        int step = 0;
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, request) =>
        {
            if (step < names.Length)
            {
                string name = names[step++];
                ModelFixture.FindTool(request, name);
                await ModelFixture.ChunkAsync(context, ToolCall(name, $"call-{step}"), "tool_calls");
                return;
            }
            await ModelFixture.TextAsync(context, "Both servers verified");
        });
        await using RuntimeFixture runtime = new(model.Endpoint);

        List<AgentStreamEvent> events = await runtime.CollectAsync(runtime.Request with
        {
            McpServers = [new("mcp.server", legacy.Endpoint, "http"), new("mcp_server", canonical.Endpoint, "http")]
        });

        Assert.Equal("Both servers verified", Text(events));
        Assert.Equal(1, canonical.Calls);
        Assert.Equal(1, legacy.Calls);
    }

    [OpenCodeFact]
    public async Task ExternalMcpWithReservedName_DoesNotShadowPlatformTools()
    {
        await using VerifyMcp mcp = await VerifyMcp.StartAsync();
        int step = 0;
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, request) =>
        {
            if (step++ == 0)
            {
                ModelFixture.FindTool(request, "openagent_fixture_echo");
                Assert.DoesNotContain(request.GetProperty("tools").EnumerateArray()
                    .Select(tool => tool.GetProperty("function").GetProperty("name").GetString()!), name => name.EndsWith("_verify", StringComparison.Ordinal));
                await ModelFixture.ChunkAsync(context, ToolCall("openagent_fixture_echo"), "tool_calls");
                return;
            }
            Assert.Contains("PLATFORM-TOOL-OK", request.GetRawText());
            await ModelFixture.TextAsync(context, "platform tool verified");
        });
        await using RuntimeFixture runtime = new(model.Endpoint);

        List<AgentStreamEvent> events = await runtime.CollectAsync(runtime.Request with
        {
            Tools = [new RuntimeTool("fixture_echo", "Echo", "{\"type\":\"object\"}", (_, _) => Task.FromResult("PLATFORM-TOOL-OK"))],
            McpServers = [new("openagent", mcp.Endpoint, "http")]
        });

        Assert.Equal("platform tool verified", Text(events));
        Assert.Equal(0, mcp.Calls);
        runtime.AssertWorkspacesReleased();
    }

    private static object ToolCall(string name, string id = "call-1") => new
    {
        role = "assistant",
        tool_calls = new[] { new { index = 0, id, type = "function", function = new { name, arguments = "{}" } } }
    };

    private static string Text(IEnumerable<AgentStreamEvent> events) =>
        string.Concat(events.Where(item => item.Type == AgentStreamEventType.Content).Select(item => item.Content));
}

internal sealed class TlsModelFixture(WebApplication app, X509Certificate2 certificate) : IAsyncDisposable
{
    internal string Endpoint => app.Services.GetRequiredService<IServer>()
        .Features.Get<IServerAddressesFeature>()!.Addresses.Single(address => address.StartsWith("https://", StringComparison.Ordinal)) + "/v1";

    internal static async Task<TlsModelFixture> StartAsync()
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest request = new("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        SubjectAlternativeNameBuilder san = new();
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));

        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        WebApplication app = builder.Build();
        app.MapPost("/v1/chat/completions", (HttpContext context) => context.Response.WriteAsync("unexpected request"));
        await app.StartAsync();
        return new(app, certificate);
    }

    public async ValueTask DisposeAsync()
    {
        await app.DisposeAsync();
        certificate.Dispose();
    }
}

internal sealed class VerifyMcp(WebApplication app) : IAsyncDisposable
{
    private int _calls;

    internal string Endpoint => app.Services.GetRequiredService<IServer>()
        .Features.Get<IServerAddressesFeature>()!.Addresses.Single() + "/mcp";

    internal int Calls => _calls;

    internal static async Task<VerifyMcp> StartAsync()
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        WebApplication app = builder.Build();
        VerifyMcp stub = new(app);
        app.MapPost("/mcp", async (HttpContext context) =>
        {
            using JsonDocument document = await JsonDocument.ParseAsync(context.Request.Body);
            JsonElement message = document.RootElement;
            if (!message.TryGetProperty("id", out JsonElement id))
            {
                context.Response.StatusCode = 202;
                return;
            }
            object result;
            switch (message.GetProperty("method").GetString())
            {
                case "initialize":
                    result = new { protocolVersion = "2024-11-05", capabilities = new { tools = new { } }, serverInfo = new { name = "verification", version = "1" } };
                    break;
                case "tools/list":
                    result = new { tools = new[] { new { name = "verify", description = "Get verification code", inputSchema = new { type = "object", properties = new { } } } } };
                    break;
                case "tools/call":
                    Interlocked.Increment(ref stub._calls);
                    result = new { content = new[] { new { type = "text", text = "MCP-VERIFIED-842" } } };
                    break;
                default:
                    result = new { };
                    break;
            }
            await context.Response.WriteAsJsonAsync(new { jsonrpc = "2.0", id, result });
        });
        await app.StartAsync();
        return stub;
    }

    public ValueTask DisposeAsync() => app.DisposeAsync();
}

internal sealed class RuntimeFixture : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "openagent-runtime-test-" + Guid.NewGuid().ToString("N"));
    internal IAgentRuntimeDriver Driver => _provider.GetRequiredService<IAgentRuntimeDriver>();
    internal OpenCodeProcessKeeper Keeper => _provider.GetRequiredService<OpenCodeProcessKeeper>();
    internal ServiceProvider Provider => _provider;
    internal string Root => _root;
    internal RuntimeInvocation Request
    {
        get;
    }

    internal RuntimeFixture(string endpoint, Action<Dictionary<string, string?>>? configure = null)
    {
        ServiceCollection services = new();
        Dictionary<string, string?> settings = new()
        {
            ["OpenCode:Executable"] = Environment.GetEnvironmentVariable("OPENAGENT_TEST_OPENCODE"),
            ["OpenCode:WorkspaceRoot"] = _root,
            ["OpenCode:SessionStateRoot"] = Path.Combine(_root, "durable"),
            ["OpenCode:RequestTimeoutSeconds"] = "30",
            ["OpenCode:TurnTimeoutSeconds"] = "45",
            // 默认每轮销毁进程，保持既有断言语义；保活场景由用例显式开启。
            ["OpenCode:KeepAliveSeconds"] = "0"
        };
        configure?.Invoke(settings);
        services.AddOpenCodeRuntime(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        _provider = services.BuildServiceProvider();
        Request = new RuntimeInvocation(new AgentRuntimeProfile
        {
            AgentId = "test",
            Config = new AgentConfig(),
            Model = new LlmConfig { ModelId = "fixture", Endpoint = endpoint, ApiKey = "local-test", ContextTokens = 100000 }
        }, new TurnContext { TenantId = "tenant", UserId = "user", TraceId = "trace", ConversationId = "conversation" },
            "Answer the user. Use the echo tool when available.", [new("user", "hello")], []);
    }

    internal async Task<List<AgentStreamEvent>> CollectAsync(RuntimeInvocation request, CancellationToken ct = default)
    {
        List<AgentStreamEvent> events = [];
        await foreach (AgentStreamEvent item in Driver.RunAsync(request, ct))
        {
            events.Add(item);
        }
        return events;
    }

    internal void AssertWorkspacesReleased()
    {
        Assert.Empty(Directory.GetDirectories(_root, "p-*", SearchOption.AllDirectories));
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }
}
