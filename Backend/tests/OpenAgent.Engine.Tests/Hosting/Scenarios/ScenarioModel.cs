using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using OpenAgent.Runtime.Tests;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>一次到达脚本模型的推理请求：按请求自身的内容决定下一步，不依赖调用顺序。</summary>
internal sealed class ModelCall(HttpContext context, JsonElement request)
{
    private JsonElement[]? _toolResults;

    internal HttpContext Context { get; } = context;

    internal JsonElement Request => request;

    internal string Raw => request.GetRawText();

    /// <summary>本轮已返回的工具结果（role=tool 消息）；其数量即脚本所处的步骤。</summary>
    internal JsonElement[] ToolResults => _toolResults ??= request.GetProperty("messages").EnumerateArray()
        .Where(message => message.GetProperty("role").GetString() == "tool").ToArray();

    internal JsonElement LastToolResult => ToolResults[^1];

    internal IReadOnlyList<string> ToolNames => request.TryGetProperty("tools", out JsonElement tools)
        ? tools.EnumerateArray().Select(tool => tool.GetProperty("function").GetProperty("name").GetString()!).ToArray()
        : [];

    /// <summary>最后一条用户消息的文本（OpenCode 可能把历史作为资源内嵌在同一条消息里）。</summary>
    internal string LastUserText
    {
        get
        {
            JsonElement user = request.GetProperty("messages").EnumerateArray()
                .Last(message => message.GetProperty("role").GetString() == "user");
            JsonElement content = user.GetProperty("content");
            return content.ValueKind == JsonValueKind.String
                ? content.GetString() ?? string.Empty
                : string.Join("\n", content.EnumerateArray()
                    .Where(part => part.ValueKind == JsonValueKind.Object && part.TryGetProperty("text", out var text)
                        && text.ValueKind == JsonValueKind.String)
                    .Select(part => part.GetProperty("text").GetString()));
        }
    }

    /// <summary>按后缀定位工具：平台桥工具带 openagent_ 前缀，外部 MCP 工具带 server 名前缀。</summary>
    internal string Tool(string suffix) =>
        ToolNames.Single(name => MatchesTool(name, suffix));

    /// <summary>尝试按后缀定位工具；辅助请求不携带场景工具时返回 null。</summary>
    internal string? TryTool(string suffix) =>
        ToolNames.SingleOrDefault(name => MatchesTool(name, suffix));

    private static bool MatchesTool(string name, string suffix) =>
        name == suffix || name.EndsWith("_" + suffix, StringComparison.Ordinal);

    internal Task CallAsync(string name, object arguments) => ModelFixture.ChunkAsync(Context, new
    {
        role = "assistant",
        tool_calls = new[] { new { index = 0, id = "scenario-" + Guid.NewGuid().ToString("N")[..8], type = "function",
            function = new { name, arguments = JsonSerializer.Serialize(arguments) } } }
    }, "tool_calls");

    internal Task TextAsync(string text) => ModelFixture.TextAsync(Context, text);
}

internal sealed record ModelRequest(string Authorization, JsonElement Body);

/// <summary>本地脚本模型：真实 HTTP 端点，按脚本对每次推理请求应答；断言失败在释放时原样抛出。</summary>
internal sealed class ScenarioModel(ModelFixture fixture, ConcurrentQueue<ModelRequest> requests) : IAsyncDisposable
{
    internal string Endpoint => fixture.Endpoint;

    internal IReadOnlyList<ModelRequest> Requests => requests.ToArray();

    /// <summary>指向同一端点的模型连接；ModelId 固定为 fixture，与 OpenCode 配置里的 openagent/ 前缀一致。</summary>
    internal OpenAgent.Contracts.Configuration.LlmProviderProfile Profile(string tenantId, string id, string modelId = "fixture") => new()
    {
        TenantId = tenantId, Id = id, Name = id, ModelId = modelId, Endpoint = fixture.Endpoint,
        ApiKey = "key-for-" + id, ContextTokens = 100_000
    };

    internal static async Task<ScenarioModel> StartAsync(Func<ModelCall, Task> script)
    {
        ConcurrentQueue<ModelRequest> requests = new();
        ModelFixture fixture = await ModelFixture.StartAsync((context, request) =>
        {
            requests.Enqueue(new(context.Request.Headers.Authorization.ToString(), request.Clone()));
            return script(new ModelCall(context, request));
        });
        return new ScenarioModel(fixture, requests);
    }

    public ValueTask DisposeAsync() => fixture.DisposeAsync();
}
