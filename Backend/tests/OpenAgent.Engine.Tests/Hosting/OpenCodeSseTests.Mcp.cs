using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Security;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Runtime;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>MCP 场景：真实外部 MCP server、平台工具桥、参数/结果/错误、取消、权限隔离与回收。</summary>
public sealed partial class OpenCodeSseTests
{
    /// <summary>登记连接到外部订单系统的宿主：server 按 X-API-Key 区分租户。</summary>
    private static async Task<ScenarioHost> StartMcpHostAsync(ScenarioModel model, ScenarioMcpServer orders, string tenantId = ScenarioWorld.TenantA)
    {
        ScenarioHost host = await StartScenarioHostAsync(model, tenantId);
        await host.World.AddMcpServerAsync(tenantId, "orders", orders.Endpoint, headerValue: TenantCredential(tenantId));
        return host;
    }

    private static string TenantCredential(string tenantId) =>
        tenantId == ScenarioWorld.TenantA ? "member-a" : "member-b";

    /// <summary>脚本：第一步调用指定外部工具，随后把模型看到的工具结果交给断言。</summary>
    private static Func<ModelCall, Task> CallExternalTool(string tool, object arguments, Action<string> observe, string reply = "external-tool-done") =>
        call =>
        {
            if (call.ToolResults.Length == 0)
            {
                string? target = call.TryTool(tool);
                if (target is not null)
                {
                    return call.CallAsync(target, arguments);
                }
                // 运行时会在主轮次外并发发起会话标题等不携带场景工具的辅助请求；
                // 它们不属于场景步骤，返回普通文本结束请求，避免把辅助请求误判为脚本失败。
                if (call.ToolNames.Count == 0)
                {
                    return call.TextAsync("Local test");
                }
                throw new InvalidOperationException(
                    $"Model request did not expose the expected tool '{tool}': {string.Join(", ", call.ToolNames)}");
            }
            observe(ScenarioScripts.ToolText(call.LastToolResult));
            return call.TextAsync(reply);
        };

    [ScenarioFact]
    [Trait("TestCategory", "mcp"), Trait("Scenario", "MCP-01")]
    public async Task Scenario_Mcp_ExternalToolReturnsBusinessDataWithTenantCredential()
    {
        await using ScenarioMcpServer orders = await ScenarioMcpServer.StartAsync();
        string? seenByModel = null;
        await using ScenarioModel model = await ScenarioModel.StartAsync(CallExternalTool("orders_list_orders", new { }, text => seenByModel = text));
        await using ScenarioHost host = await StartMcpHostAsync(model, orders);
        ScenarioIdentity member = Grant(host, "member");

        SseResult result = await host.StreamAsync(member, "mcp-orders", "MCP-01");

        AssertCompleted(result, host);
        JsonElement toolResult = result.Single("tool_result");
        Assert.Equal("orders_list_orders", toolResult.GetProperty("toolName").GetString());
        // 订单数据来自真实外部 server，平台只做透传：金额原样到达模型与 SSE。
        Assert.Equal("external-tool-done", result.Text);
        string ordersJson = toolResult.GetProperty("content").GetString()!;
        Assert.Contains("\"customer\":\"Alice\",\"amount\":1000", ordersJson, StringComparison.Ordinal);
        Assert.Contains("\"customer\":\"Bob\",\"amount\":2000", ordersJson, StringComparison.Ordinal);
        Assert.Contains("\"customer\":\"Carol\",\"amount\":3000", ordersJson, StringComparison.Ordinal);
        Assert.NotNull(seenByModel);
        ScenarioToolCall call = Assert.Single(orders.Calls);
        Assert.Equal("list_orders", call.Tool);
        Assert.Equal("member-a", call.Credential);
    }

    [ScenarioTheory]
    [Trait("TestCategory", "mcp"), Trait("Scenario", "MCP-02")]
    [InlineData(ScenarioWorld.TenantA)]
    [InlineData(ScenarioWorld.TenantB)]
    public async Task Scenario_Mcp_TenantCredentialAndServerCatalogAreIsolatedPerTenant(string tenantId)
    {
        await using ScenarioMcpServer orders = await ScenarioMcpServer.StartAsync();
        string[]? offered = null;
        await using ScenarioModel model = await ScenarioModel.StartAsync(call =>
        {
            offered = call.ToolNames.ToArray();
            return call.TextAsync("catalog-seen");
        });
        await using ScenarioHost host = await StartMcpHostAsync(model, orders, tenantId);
        // vault 只登记给 tenant-a：其他租户的目录里没有它，也就无法调用。
        if (tenantId == ScenarioWorld.TenantA)
        {
            await host.World.AddMcpServerAsync(ScenarioWorld.TenantA, "vault", orders.Endpoint, headerValue: "member-a");
        }
        ScenarioIdentity member = Grant(host, "member", ScenarioIdentity.FullScopes, tenantId);

        SseResult result = await host.StreamAsync(member, "mcp-catalog", "MCP-02");

        AssertCompleted(result, host);
        // 每轮会话都由运行时带着平台解析出的租户凭据完成握手。
        Assert.Equal(TenantCredential(tenantId), orders.Protocol.Last().Split("key=").Last());
        Assert.Contains("tools/list", orders.Protocol.Last() ?? string.Empty);
        Assert.Contains("orders_list_orders", offered!);
        Assert.Equal(tenantId == ScenarioWorld.TenantA, offered!.Contains("vault_vault_secret"));
    }

    [ScenarioFact]
    [Trait("TestCategory", "mcp"), Trait("Scenario", "MCP-03")]
    public async Task Scenario_Mcp_ToolArgumentsRoundTripAndBusinessErrorReachesModel()
    {
        await using ScenarioMcpServer orders = await ScenarioMcpServer.StartAsync();
        List<string> seen = [];
        async Task Respond(ModelCall call)
        {
            switch (call.ToolResults.Length)
            {
                case 0:
                    await call.CallAsync(call.Tool("orders_get_order"), new { customer = "Bob" });
                    break;
                case 1:
                    await call.CallAsync(call.Tool("orders_get_order"), new { customer = "Dave" });
                    break;
                case 2:
                    await call.CallAsync(call.Tool("orders_echo_text"), new { text = "中文 \"引号\" 与\n换行" });
                    break;
                default:
                    seen.AddRange(call.ToolResults.Select(ScenarioScripts.ToolText));
                    await call.TextAsync("three-calls-done");
                    break;
            }
        }
        await using ScenarioModel model = await ScenarioModel.StartAsync(Respond);
        await using ScenarioHost host = await StartMcpHostAsync(model, orders);
        ScenarioIdentity member = Grant(host, "member");

        SseResult result = await host.StreamAsync(member, "mcp-arguments", "MCP-03");

        AssertCompleted(result, host);
        // 每次调用先发 tool_call、参数补齐时再发一次更新帧：按调用 ID 去重计数。
        Assert.Equal(3, result.All("tool_call").Select(data => data.GetProperty("toolCallId").GetString()).Distinct().Count());
        Assert.Equal(3, result.All("tool_result").Count);
        Assert.Contains("\"customer\":\"Bob\",\"amount\":2000", seen[0], StringComparison.Ordinal);
        Assert.Contains("not_found", seen[1], StringComparison.Ordinal);
        Assert.Equal("中文 \"引号\" 与\n换行", JsonSerializer.Deserialize<JsonElement>(seen[2]).GetProperty("echoed").GetString());
        // server 端收到的参数与模型发出的完全一致（按 JSON 语义比较，不依赖转义风格）。
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(
            System.Text.Json.Nodes.JsonNode.Parse("""{"customer":"Dave"}"""),
            System.Text.Json.Nodes.JsonNode.Parse(orders.Calls.ElementAt(1).Arguments)));
        Assert.Equal("中文 \"引号\" 与\n换行", orders.Calls.ElementAt(2).Arguments);
    }

    [ScenarioTheory]
    [Trait("TestCategory", "mcp"), Trait("Scenario", "MCP-04")]
    [InlineData("error")]
    [InlineData("throw")]
    public async Task Scenario_Mcp_ToolFailureIsReportedToModelWithoutLeakingServerInternals(string mode)
    {
        await using ScenarioMcpServer orders = await ScenarioMcpServer.StartAsync();
        string? seenByModel = null;
        await using ScenarioModel model = await ScenarioModel.StartAsync(CallExternalTool("orders_fail", new { mode }, text => seenByModel = text));
        await using ScenarioHost host = await StartMcpHostAsync(model, orders);
        ScenarioIdentity member = Grant(host, "member");

        SseResult result = await host.StreamAsync(member, "mcp-fail-" + mode, "MCP-04");

        AssertCompleted(result, host);
        Assert.Single(result.All("tool_result"));
        if (mode == "error")
        {
            // 工具级错误结果：server 给出的可读原因原样到达模型，由模型决定下一步。
            Assert.Contains("could not be processed", seenByModel!, StringComparison.Ordinal);
        }
        else
        {
            // server 内部异常：模型只拿到运行时包装的 tool.execution 错误信封。
            Assert.Contains("\"type\":\"tool.execution\"", seenByModel!, StringComparison.Ordinal);
            Assert.Contains("\"message\"", seenByModel!, StringComparison.Ordinal);
        }
        // server 的异常堆栈与内部消息不进入模型上下文、SSE 与持久化历史。
        Assert.DoesNotContain("remote-secret", seenByModel!, StringComparison.Ordinal);
        Assert.DoesNotContain("remote-secret", result.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("remote-secret", JsonSerializer.Serialize(host.FindRecord(ScenarioWorld.TenantA, "mcp-fail-" + mode)), StringComparison.Ordinal);
    }

    [ScenarioFact]
    [Trait("TestCategory", "mcp"), Trait("Scenario", "MCP-06")]
    public async Task Scenario_Mcp_DisabledToolsAreHiddenWhileSiblingToolsStayAvailable()
    {
        await using ScenarioMcpServer orders = await ScenarioMcpServer.StartAsync();
        string[]? offered = null;
        await using ScenarioModel model = await ScenarioModel.StartAsync(call =>
        {
            offered = call.ToolNames.ToArray();
            return call.TextAsync("policy-seen");
        });
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        await host.World.AddMcpServerAsync(ScenarioWorld.TenantA, "orders", orders.Endpoint, headerValue: "member-a",
            disabledTools: ["fail", "wait"]);
        ScenarioIdentity member = Grant(host, "member");

        AssertCompleted(await host.StreamAsync(member, "mcp-disabled", "MCP-06"), host);

        string[] tools = offered!;
        Assert.Contains("orders_list_orders", tools);
        Assert.Contains("orders_get_order", tools);
        Assert.DoesNotContain("orders_fail", tools);
        Assert.DoesNotContain("orders_wait", tools);
    }

    [ScenarioFact]
    [Trait("TestCategory", "permission"), Trait("Scenario", "PERM-15")]
    public async Task Scenario_Permission_WithoutMcpUseScope_ExternalServersAreNotPassedToTheRuntime()
    {
        await using ScenarioMcpServer orders = await ScenarioMcpServer.StartAsync();
        string[]? offered = null;
        await using ScenarioModel model = await ScenarioModel.StartAsync(call =>
        {
            offered = call.ToolNames.ToArray();
            return call.TextAsync("no-mcp-for-you");
        });
        await using ScenarioHost host = await StartMcpHostAsync(model, orders);
        ScenarioIdentity chatter = Grant(host, "chatter", "agent.execute model.invoke tool.use function.use");

        SseResult result = await host.StreamAsync(chatter, "perm-mcp", "PERM-15");

        AssertCompleted(result, host);
        Assert.DoesNotContain(offered!, tool => tool.StartsWith("orders_", StringComparison.Ordinal));
        Assert.Empty(orders.Calls);
    }

    [ScenarioFact]
    [Trait("TestCategory", "mcp"), Trait("Scenario", "MCP-09")]
    [Trait("TestCategory", "combined"), Trait("Scenario", "COMBO-14")]
    public async Task Scenario_Mcp_CancellingTheTurnCutsOffTheExternalToolCall()
    {
        await using ScenarioMcpServer orders = await ScenarioMcpServer.StartAsync();
        await using ScenarioModel model = await ScenarioModel.StartAsync(call => call.ToolResults.Length == 0
            ? call.CallAsync(call.Tool("orders_wait"), new { seconds = 60 })
            : call.TextAsync("wait-finished"));
        await using ScenarioHost host = await StartMcpHostAsync(model, orders);
        ScenarioIdentity member = Grant(host, "member");
        using HttpRequestMessage request = host.ChatRequest(member, "mcp-cancel", "MCP-09");
        using HttpResponseMessage response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        using StreamReader reader = new(await response.Content.ReadAsStreamAsync(), leaveOpen: true);
        List<string> consumed = [];
        string? line;
        while ((line = await reader.ReadLineAsync(deadline.Token)) is not null)
        {
            consumed.Add(line);
            if (line.Contains("\"toolName\":\"orders_wait\"", StringComparison.Ordinal))
            {
                break;
            }
        }
        using HttpResponseMessage cancel = await host.SendAsync(member, HttpMethod.Post, "/api/v1/agent/conversations/mcp-cancel/cancel");
        string rest = await reader.ReadToEndAsync(deadline.Token);
        Stopwatch stopwatch = Stopwatch.StartNew();
        while (orders.CancelledWaits.IsEmpty && stopwatch.Elapsed < TimeSpan.FromSeconds(15))
        {
            await Task.Delay(50);
        }

        Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);
        Assert.Contains("orders_wait", string.Join("\n", consumed), StringComparison.Ordinal);
        Assert.DoesNotContain("event: error", rest, StringComparison.Ordinal);
        Assert.Contains("\"status\":\"Cancelled\"", rest, StringComparison.Ordinal);
        Assert.Equal(ConversationStatus.Cancelled, host.FindRecord(ScenarioWorld.TenantA, "mcp-cancel")!.Status);
        // 整轮取消会一路传到外部 server：进行中的调用被中断，而不是跑满 60 秒。
        Assert.NotEmpty(orders.CancelledWaits);
    }

    /// <summary>向主站端口的工具桥发起一次真实的 MCP tools/call。</summary>
    private static async Task<HttpResponseMessage> CallBridgeAsync(HttpClient client, string endpoint, string? authorization)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, endpoint);
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }
        request.Content = JsonContent.Create(new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "echo", arguments = new { text = "bridge" } }
        });
        return await client.SendAsync(request);
    }

    [ScenarioFact]
    [Trait("TestCategory", "mcp"), Trait("Scenario", "MCP-10")]
    public async Task Scenario_Mcp_ToolBridgeIsPerTurnAndRevokedWithTheTurn()
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.Saying("unused"));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        RuntimeToolBridge bridge = host.Services.GetRequiredService<OpenAgent.Runtime.RuntimeToolBridge>();
        RuntimeTool echo = new("echo", "Echo", """{"type":"object"}""", (_, _) => Task.FromResult("BRIDGE-OK"));
        using CancellationTokenSource turn = new();
        static TurnContext Identity(string conversationId) => new()
        {
            TenantId = ScenarioWorld.TenantA, UserId = "member", AgentId = "default",
            ConversationId = conversationId, TraceId = Guid.NewGuid().ToString("N")
        };
        await using RuntimeToolLease first = await bridge.RegisterAsync([echo], turn.Token, Identity("bridge-turn-1"), "member");
        await using RuntimeToolLease second = await bridge.RegisterAsync([], turn.Token, Identity("bridge-turn-2"), "member");

        string? bearer = first.Server.Headers!.Single(header => header.Name == "Authorization").Value;
        string? otherBearer = second.Server.Headers!.Single(header => header.Name == "Authorization").Value;
        using HttpResponseMessage anonymous = await CallBridgeAsync(host.Client, first.Server.Url!, null);
        using HttpResponseMessage wrongTurn = await CallBridgeAsync(host.Client, first.Server.Url!, otherBearer);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        // Both leases share the endpoint. The second bearer has an empty tool catalog.
        Assert.Equal(HttpStatusCode.OK, wrongTurn.StatusCode);
        string denied = await wrongTurn.Content.ReadAsStringAsync();
        Assert.Contains("Tool not found.", denied, StringComparison.Ordinal);
        Assert.DoesNotContain("BRIDGE-OK", denied, StringComparison.Ordinal);
        using (HttpResponseMessage ok = await CallBridgeAsync(host.Client, first.Server.Url!, bearer))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Contains("BRIDGE-OK", await ok.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        // 桥挂载在主站端口，没有额外监听；路径只对 loopback 且持有本轮 bearer 的调用方可见。
        Assert.Equal(host.Endpoint.TrimEnd('/') + "/runtime-tools", first.Server.Url);
        Assert.NotEqual(bearer, otherBearer);

        await first.DisposeAsync();
        using HttpResponseMessage revoked = await CallBridgeAsync(host.Client, first.Server.Url!, bearer);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
    }
}
