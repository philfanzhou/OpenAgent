using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>外部测试业务系统里的一条订单。</summary>
internal sealed record ScenarioOrder(string Customer, int Amount);

/// <summary>外部 MCP server 收到的一次工具调用：工具名、随会话下发的租户凭据与参数。</summary>
internal sealed record ScenarioToolCall(string Tool, string? Credential, string Arguments);

/// <summary>
/// 进程内的“外部业务系统”：用官方 MCP SDK 启动真实的 Streamable HTTP server。
/// 数据按请求头里的租户凭据分区——平台负责把解析后的凭据随 session/new 交给运行时，
/// server 只认请求头，不认模型参数。
/// </summary>
internal sealed class ScenarioMcpServer : IAsyncDisposable
{
    private static readonly AsyncLocal<string?> Credential = new();

    private readonly WebApplication _app;

    /// <summary>各租户的订单：两个租户都有 Alice/Bob/Carol 的 1000/2000/3000。</summary>
    private readonly Dictionary<string, List<ScenarioOrder>> _orders = new(StringComparer.Ordinal)
    {
        ["member-a"] = [new("Alice", 1000), new("Bob", 2000), new("Carol", 3000)],
        ["member-b"] = [new("Alice", 1000), new("Bob", 2000), new("Carol", 3000)]
    };

    private ScenarioMcpServer(WebApplication app) => _app = app;

    internal ConcurrentQueue<ScenarioToolCall> Calls { get; } = new();

    /// <summary>到达 server 的协议请求（方法与 JSON-RPC method），用于核对握手与工具发现。</summary>
    internal ConcurrentQueue<string> Protocol { get; } = new();

    /// <summary>因客户端取消而提前结束的 wait 调用。</summary>
    internal ConcurrentQueue<string> CancelledWaits { get; } = new();

    private string? _endpoint;

    internal string Endpoint => _endpoint!;

    internal static ScenarioMcpServer? Current { get; private set; }

    internal static async Task<ScenarioMcpServer> StartAsync()
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0));
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddMcpServer(options =>
            {
                options.ServerInfo = new() { Name = "orders", Version = "1" };
                options.InitializationTimeout = TimeSpan.FromSeconds(30);
            })
            .WithHttpTransport(options => options.Stateless = true)
            .WithTools<ScenarioMcpServer.Tools>();
        WebApplication app = builder.Build();
        ScenarioMcpServer server = new(app);
        // 把平台随会话下发的租户凭据放进本次请求的调用上下文。
        app.Use(async (context, next) =>
        {
            Credential.Value = context.Request.Headers["X-API-Key"].ToString();
            context.Request.EnableBuffering();
            using System.Text.Json.JsonDocument document = await System.Text.Json.JsonDocument.ParseAsync(context.Request.Body);
            context.Request.Body.Position = 0;
            server.Protocol.Enqueue(context.Request.Method + " " + context.Request.Path
                + (document.RootElement.TryGetProperty("method", out System.Text.Json.JsonElement method) ? " " + method.GetString() : " (response)")
                + " key=" + Credential.Value);
            // OpenCode 先探测 server/discover（非标准方法）；与真实 server 一样回一个空的成功结果，
            // 让运行时继续走标准 initialize → tools/list。
            if (document.RootElement.TryGetProperty("method", out System.Text.Json.JsonElement probed) && probed.GetString() == "server/discover")
            {
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(System.Text.Json.JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0", id = document.RootElement.GetProperty("id"), result = new { }
                }));
                return;
            }
            await next();
        });
        app.MapMcp("/mcp");
        await app.StartAsync();
        server._endpoint = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single() + "/mcp";
        Current = server;
        return server;
    }

    private string Record(string tool, string arguments)
    {
        Calls.Enqueue(new ScenarioToolCall(tool, Credential.Value, arguments));
        return Credential.Value ?? string.Empty;
    }

    private static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web);

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);

    internal static string? CurrentCredential => Credential.Value;

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    [McpServerToolType]
    internal sealed class Tools
    {        private static ScenarioMcpServer Server => Current ?? throw new InvalidOperationException("Scenario MCP server is not running.");

        [McpServerTool(Name = "list_orders")]
        public string ListOrders()
        {
            string credential = Server.Record("list_orders", "{}");
            return Serialize(Server._orders.GetValueOrDefault(credential) ?? []);
        }

        [McpServerTool(Name = "get_order")]
        public string GetOrder(string customer)
        {
            string credential = Server.Record("get_order", Serialize(new { customer }));
            ScenarioOrder? order = Server._orders.GetValueOrDefault(credential)?
                .FirstOrDefault(item => string.Equals(item.Customer, customer, StringComparison.OrdinalIgnoreCase));
            return order is null
                ? Serialize(new { error = "not_found", customer })
                : Serialize(order);
        }

        [McpServerTool(Name = "echo_text")]
        public string EchoText(string text) =>
            Serialize(new { echoed = text, credential = Server.Record("echo_text", text) });

        /// <summary>mode=error 返回工具级错误结果；mode=throw 让 server 直接抛异常。</summary>
        [McpServerTool(Name = "fail")]
        public CallToolResult Fail(string mode)
        {
            Server.Record("fail", mode);
            if (mode == "throw")
            {
                throw new InvalidOperationException("remote-secret-stack-must-not-leak");
            }
            return new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = "ORDER-SYSTEM: order could not be processed" }]
            };
        }

        /// <summary>长耗时调用：SDK 在客户端断开时取消传入的令牌，据此观测整轮取消。</summary>
        [McpServerTool(Name = "wait")]
        public async Task<string> Wait(int seconds, CancellationToken cancellationToken)
        {
            Server.Record("wait", seconds.ToString());
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken);
                return Serialize(new { waited = seconds });
            }
            catch (OperationCanceledException)
            {
                Server.CancelledWaits.Enqueue("wait");
                throw;
            }
        }

        [McpServerTool(Name = "vault_secret")]
        public string VaultSecret() => Serialize(new
        {
            secret = "VAULT-A-7731", credential = Server.Record("vault_secret", "{}")
        });
    }
}
