using System.Collections.Concurrent;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace OpenAgent.Runtime.Tests;

// Independent cold harness fixtures compete for CPU and bootstrap work; capacity tests drive their own concurrency.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RealOpenCodeCollection
{
    public const string Name = "Real OpenCode";
}

/// <summary>一次到达本地模型端点的用户推理请求：序号、Authorization 头与完整请求体。</summary>
internal sealed record ModelRequest(int Index, string? Authorization, JsonElement Body);

internal sealed class ModelFixture(
    WebApplication app,
    ConcurrentQueue<Exception> failures,
    ConcurrentQueue<ModelRequest> requests) : IAsyncDisposable
{
    internal string Endpoint => app.Services.GetRequiredService<IServer>()
        .Features.Get<IServerAddressesFeature>()!.Addresses.Single() + "/v1";

    /// <summary>按到达顺序保存的主推理请求（不含标题生成等辅助请求）。</summary>
    internal IReadOnlyList<ModelRequest> Requests => requests.ToArray();

    internal int RequestCount => requests.Count;

    internal static async Task<ModelFixture> StartAsync(Func<HttpContext, JsonElement, Task> respond)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        WebApplication app = builder.Build();
        ConcurrentQueue<Exception> failures = new();
        ConcurrentQueue<ModelRequest> requests = new();
        app.MapPost("/v1/chat/completions", async (HttpContext context) =>
        {
            using JsonDocument document = await JsonDocument.ParseAsync(context.Request.Body);
            // OpenCode 的标题生成是独立的辅助请求，不作为受测的用户推理轮次。
            if (document.RootElement.GetProperty("messages").EnumerateArray().Any(message =>
                message.GetProperty("role").GetString() == "system"
                && message.GetProperty("content").ValueKind == JsonValueKind.String
                && IsTitlePrompt(message.GetProperty("content").GetString()!)))
            {
                await TextAsync(context, "Local test");
                return;
            }
            try
            {
                // 标题等辅助请求不计入；这里只记录受测的用户推理轮次。
                requests.Enqueue(new ModelRequest(
                    requests.Count + 1,
                    context.Request.Headers.Authorization.ToString(),
                    document.RootElement.Clone()));
                await respond(context, document.RootElement);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // 服务端断言不能被 Kestrel 吞成可重试 500；直接结束模型请求并在释放时报告原错。
                failures.Enqueue(error);
                context.Response.StatusCode = 400;
            }
        });
        await app.StartAsync();
        return new ModelFixture(app, failures, requests);
    }

    private static bool IsTitlePrompt(string prompt) =>
        prompt.StartsWith("You are a title generator", StringComparison.Ordinal)
        || prompt.StartsWith("You name conversations so the user can find them later", StringComparison.Ordinal);

    internal static JsonElement FindTool(JsonElement request, params string[] names) =>
        Assert.Single(request.GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("function")),
            tool => names.Contains(tool.GetProperty("name").GetString(), StringComparer.Ordinal));

    internal static string? CompactionSummary(JsonElement request, string summary)
    {
        if (request.GetRawText().Contains("You MUST use this format for your response", StringComparison.Ordinal))
        {
            return "## Objective\n- " + summary;
        }
        return request.GetProperty("messages").EnumerateArray().Any(message =>
            message.GetProperty("role").GetString() == "system"
            && message.GetProperty("content").ToString().Contains("summar", StringComparison.OrdinalIgnoreCase))
            ? summary
            : null;
    }

    internal static Task TextAsync(HttpContext context, string text) => ChunkAsync(context, new { role = "assistant", content = text }, "stop");

    internal static async Task ChunkAsync(HttpContext context, object delta, string finish)
    {
        context.Response.ContentType = "text/event-stream";
        object Chunk(object value, string? reason) => new
        {
            id = "test",
            @object = "chat.completion.chunk",
            created = 1,
            model = "fixture",
            choices = new[] { new { index = 0, delta = value, finish_reason = reason } }
        };
        await context.Response.WriteAsync("data: " + JsonSerializer.Serialize(Chunk(delta, null)) + "\n\n");
        await context.Response.WriteAsync("data: " + JsonSerializer.Serialize(Chunk(new
        {
        }, finish)) + "\n\ndata: [DONE]\n\n");
    }

    public async ValueTask DisposeAsync()
    {
        await app.DisposeAsync();
        if (failures.TryDequeue(out Exception? error))
        {
            ExceptionDispatchInfo.Capture(error).Throw();
        }
    }
}

internal class OpenCodeFactAttribute : FactAttribute
{
    public OpenCodeFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENAGENT_TEST_OPENCODE")))
        {
            Skip = "Set OPENAGENT_TEST_OPENCODE to the OpenCode executable for real harness tests.";
        }
    }
}

internal sealed class OpenCodeTheoryAttribute : TheoryAttribute
{
    public OpenCodeTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENAGENT_TEST_OPENCODE")))
            Skip = "Set OPENAGENT_TEST_OPENCODE for real harness tests.";
    }
}

internal sealed class OpenCodeUnixFactAttribute : FactAttribute
{
    public OpenCodeUnixFactAttribute(bool requiresHarness = false)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip = "Unix filesystem permissions/link test; Windows requires separate service-account ACL validation.";
        }
        else if (requiresHarness && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENAGENT_TEST_OPENCODE")))
        {
            Skip = "Set OPENAGENT_TEST_OPENCODE to the OpenCode executable for real harness tests.";
        }
    }
}

internal sealed class OpenCodeUnixTheoryAttribute : TheoryAttribute
{
    public OpenCodeUnixTheoryAttribute(bool requiresHarness = false)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip = "Unix symbolic-link test; Windows reparse points require separate environment validation.";
        }
        else if (requiresHarness && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENAGENT_TEST_OPENCODE")))
        {
            Skip = "Set OPENAGENT_TEST_OPENCODE to the OpenCode executable for real harness tests.";
        }
    }
}

internal sealed class OpenCodeLinuxFactAttribute : OpenCodeFactAttribute
{
    public OpenCodeLinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "Linux-only real harness process-view boundary probe.";
        }
    }
}

/// <summary>
/// #349：需要 cgroup v2 委托（服务/测试用户可写）的真实资源约束用例。
/// 探测失败（只读挂载、未委托、非 Linux）直接 Skip，不让用例失败。
/// </summary>
internal sealed class OpenCodeCgroupFactAttribute : FactAttribute
{
    public OpenCodeCgroupFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "Linux cgroup v2 delegation required.";
            return;
        }
        try
        {
            string? unified = File.ReadLines("/proc/self/cgroup")
                .FirstOrDefault(line => line.StartsWith("0::/", StringComparison.Ordinal));
            if (unified is null)
            {
                Skip = "No unified cgroup v2 hierarchy.";
                return;
            }
            string root = ResolveTestRoot(unified);
            string probe = Path.Combine(root, "openagent-probe-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(probe);
            File.WriteAllText(Path.Combine(probe, "cpu.max"), "1000 100000");
            Directory.Delete(probe);
        }
        catch (Exception)
        {
            Skip = "cgroup v2 root is not delegated/writable for the test user.";
        }
    }

    internal static string ResolveTestRoot(string unified) =>
        Environment.GetEnvironmentVariable("OPENAGENT_TEST_CGROUP_ROOT")
        ?? Path.GetFullPath(Path.Combine("/sys/fs/cgroup", unified[4..].Trim().TrimStart('/')));
}

internal sealed class OpenCodeLinuxTheoryAttribute : TheoryAttribute
{
    public OpenCodeLinuxTheoryAttribute()
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENAGENT_TEST_OPENCODE")))
        {
            Skip = "Linux real harness execution requires OPENAGENT_TEST_OPENCODE, Node and Python.";
        }
    }
}

/// <summary>真实进程 + 仅 Windows：PATH/PATHEXT 命令名解析行为回归。</summary>
internal sealed class OpenCodeWindowsFactAttribute : OpenCodeFactAttribute
{
    public OpenCodeWindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Windows-only: command-name resolution through PATH/PATHEXT.";
        }
    }
}
