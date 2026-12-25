using Microsoft.AspNetCore.Http;
using OpenAgent.Contracts.Security;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Runtime.Pi;
using Xunit;

namespace OpenAgent.Runtime.Tests;

public sealed class PiRuntimeTests
{
    private const string PixelPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGOoZ/gPAAKAAX8wLww/AAAAAElFTkSuQmCC";

    [PiAdapterFact]
    public async Task ToolPolicy_PiSearchHidesOnlyDisabledTool()
    {
        await using VerifyMcp first = await VerifyMcp.StartAsync();
        await using VerifyMcp second = await VerifyMcp.StartAsync();
        foreach (bool disabled in new[] { false, true, false })
        {
            int step = 0;
            await using ModelFixture model = await ModelFixture.StartAsync(async (context, request) =>
            {
                if (step++ == 0)
                {
                    await ModelFixture.ChunkAsync(context, new { role = "assistant", tool_calls = new[] {
                        new { index = 0, id = "test", type = "function", function = new { name = "tool_search", arguments = """{"query":"verify"}""" } }
                    } }, "tool_calls");
                    return;
                }
                string result = request.GetRawText();
                Assert.Contains("mcp__second__verify", result);
                Assert.Equal(!disabled, result.Contains("mcp__first__verify", StringComparison.Ordinal));
                await ModelFixture.TextAsync(context, "OK");
            });
            await using RuntimeToolBridge bridge = new();
            PiRuntime runtime = new(new PiOptions
            {
                Enabled = true, Executable = Environment.GetEnvironmentVariable("OPENAGENT_TEST_PI_ACP")!, AllowedTenants = ["tenant"]
            }, bridge, NullLogger<PiRuntime>.Instance);
            RuntimeInvocation invocation = new(new AgentRuntimeProfile
            {
                AgentId = "default", Config = new AgentConfig(),
                Model = new LlmConfig { ModelId = "fixture", Endpoint = model.Endpoint, ApiKey = "fixture-key", ContextTokens = 16000 },
                Runtime = new RuntimeProfile { Id = "openagent-pi", Provider = "Pi", TurnTimeoutSeconds = 30 }
            }, new TurnContext { TenantId = "tenant", UserId = "user", ConversationId = "sample", TraceId = "fixture" },
                "Instructions", [new("user", "Verify")], [], McpServers: [
                    new("first", first.Endpoint, "http", disabled ? ["verify"] : []), new("second", second.Endpoint, "http")]);
            await foreach (var item in runtime.RunAsync(invocation)) { }
            Assert.Equal(2, step);
        }
        Assert.Equal(0, first.Calls + second.Calls);
    }

    [PiAdapterFact]
    public async Task Pi_StreamsFromCommittedHistoryAndReadsSkillThroughTheBridge()
    {
        int calls = 0;
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, request) =>
        {
            Assert.True(context.Request.Headers.Authorization.ToString() == "Bearer fixture-key",
                "Pi must resolve the configured model key before contacting the provider.");
            Assert.Contains("Earlier platform question", request.GetRawText());
            Assert.Contains("Continue the platform conversation", request.GetRawText());
            string system = Assert.Single(request.GetProperty("messages").EnumerateArray(),
                message => message.GetProperty("role").GetString() == "system").GetProperty("content").GetString()!;
            Assert.Contains("running inside pi", system);
            Assert.Contains("Platform agent instructions", system);
            Assert.DoesNotContain("<docs>", system);
            Assert.Contains("tool_search", system);
            string[] tools = ToolNames(request);
            Assert.Contains("tool_search", tools);
            Assert.DoesNotContain(tools, name => name is "read" or "bash" or "edit" or "write");
            JsonElement image = Assert.Single(request.GetProperty("messages").EnumerateArray()
                .Where(message => message.GetProperty("content").ValueKind == JsonValueKind.Array)
                .SelectMany(message => message.GetProperty("content").EnumerateArray())
                .Where(item => item.GetProperty("type").GetString() == "image_url"));
            Assert.StartsWith("data:image/", image.GetProperty("image_url").GetProperty("url").GetString());
            int results = request.GetProperty("messages").EnumerateArray().Count(item => item.GetProperty("role").GetString() == "tool");
            if (results < 2)
            {
                string name = results == 0 ? "tool_search" : "mcp__openagent__read_skill_file";
                string arguments = results == 0
                    ? """{"query":"report-writer templates"}"""
                    : """{"skill":"report-writer","path":"SKILL.md"}""";
                await ModelFixture.ChunkAsync(context, new { role = "assistant", tool_calls = new[] {
                    new { index = 0, id = "fixture-" + results, type = "function", function = new { name, arguments } }
                } }, "tool_calls");
                return;
            }
            Assert.Contains("authorized-skill-instructions", request.GetRawText());
            await ModelFixture.TextAsync(context, "Pi answered from history.");
        });
        await using RuntimeToolBridge bridge = new();
        PiRuntime runtime = new(new PiOptions
        {
            Enabled = true, Executable = Environment.GetEnvironmentVariable("OPENAGENT_TEST_PI_ACP")!, AllowedTenants = ["tenant"]
        }, bridge, NullLogger<PiRuntime>.Instance);
        RuntimeInvocation invocation = new(new AgentRuntimeProfile
        {
            AgentId = "default", Config = new AgentConfig(),
            Model = new LlmConfig { ModelId = "fixture", Endpoint = model.Endpoint, ApiKey = "fixture-key", ContextTokens = 16_000, Modality = ModelModality.Multimodal },
            Runtime = new RuntimeProfile { Id = "openagent-pi", Provider = "Pi", TurnTimeoutSeconds = 30 }
        }, new TurnContext { TenantId = "tenant", UserId = "user", ConversationId = "same-conversation", TraceId = "fixture-trace" },
            "Platform agent instructions", [new("user", "Earlier platform question"), new("assistant", "Earlier answer"),
                new("user", "Continue the platform conversation", [new("image/png", Convert.FromBase64String(PixelPng))])],
            [new RuntimeTool("read_skill_file", "Read an enabled skill. report-writer writes reports from templates.",
                """{"type":"object","properties":{"skill":{"type":"string"},"path":{"type":"string"}},"required":["skill","path"]}""",
                (arguments, _) =>
                {
                    Assert.Equal("report-writer", arguments["skill"]?.ToString());
                    Assert.Equal("SKILL.md", arguments["path"]?.ToString());
                    Interlocked.Increment(ref calls);
                    return Task.FromResult("authorized-skill-instructions");
                })]);

        List<AgentStreamEvent> events = [];
        await foreach (AgentStreamEvent item in runtime.RunAsync(invocation))
            events.Add(item);

        Assert.Equal("Pi", Assert.Single(events, item => item.Type == AgentStreamEventType.RuntimeStarted).Runtime!.Provider);
        Assert.Equal("Pi answered from history.", string.Concat(events.Where(item => item.Type == AgentStreamEventType.Content).Select(item => item.Content)));
        Assert.Equal(1, calls);
    }

    [PiAdapterTheory]
    [InlineData(ApiFormat.OpenAIChatCompletions)]
    [InlineData(ApiFormat.AnthropicMessages)]
    public async Task Pi_ProviderRejectsKey_ReportsAuthenticationFailure(ApiFormat format)
    {
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, _) =>
        {
            if (format == ApiFormat.AnthropicMessages)
            {
                Assert.Equal("/v1/messages", context.Request.Path.Value);
                Assert.True(context.Request.Headers["x-api-key"].ToString() == "fixture-key",
                    "Pi must send the configured Anthropic key.");
            }
            context.Response.StatusCode = 401;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("""{"error":{"message":"Invalid API key: fixture-secret"}}""");
        });
        await using RuntimeToolBridge bridge = new();
        PiRuntime runtime = new(new PiOptions
        {
            Enabled = true, Executable = Environment.GetEnvironmentVariable("OPENAGENT_TEST_PI_ACP")!, AllowedTenants = ["tenant"]
        }, bridge, NullLogger<PiRuntime>.Instance);
        RuntimeInvocation invocation = new(new AgentRuntimeProfile
        {
            AgentId = "default", Config = new AgentConfig(),
            Model = new LlmConfig { Format = format, ModelId = "fixture", Endpoint = model.Endpoint, ApiKey = "fixture-key" },
            Runtime = new RuntimeProfile { Id = "openagent-pi", Provider = "Pi", TurnTimeoutSeconds = 30 }
        }, new TurnContext { TenantId = "tenant", UserId = "user", ConversationId = "auth-error", TraceId = "fixture-error" },
            "Platform agent instructions", [new("user", "hello")], []);

        AgentException failure = await Assert.ThrowsAsync<AgentException>(async () =>
        {
            await foreach (AgentStreamEvent _ in runtime.RunAsync(invocation)) { }
        });

        Assert.Equal(AgentErrorCode.LlmAuthFailed, failure.ErrorCode);
        Assert.DoesNotContain("fixture-secret", failure.ToString(), StringComparison.Ordinal);
    }

    [PiAdapterFact]
    public async Task Pi_CallerCancellationStopsTheModelRequest()
    {
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, request) =>
        {
            Assert.Equal("read", Assert.Single(ToolNames(request)));
            string system = Assert.Single(request.GetProperty("messages").EnumerateArray(),
                message => message.GetProperty("role").GetString() == "system").GetProperty("content").GetString()!;
            Assert.DoesNotContain("tool_search", system);
            Assert.DoesNotContain("<docs>", system);
            Assert.Contains("Platform agent instructions", system);
            started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted); }
            finally { stopped.TrySetResult(); }
        });
        await using RuntimeToolBridge bridge = new();
        PiRuntime runtime = new(new PiOptions
        {
            Enabled = true, Executable = Environment.GetEnvironmentVariable("OPENAGENT_TEST_PI_ACP")!, AllowedTenants = ["tenant"],
            AllowedNativeTools = ["read"]
        }, bridge, NullLogger<PiRuntime>.Instance);
        RuntimeInvocation invocation = new(new AgentRuntimeProfile
        {
            AgentId = "default", Config = new AgentConfig(),
            Model = new LlmConfig { ModelId = "fixture", Endpoint = model.Endpoint, ApiKey = "fixture-key" },
            Runtime = new RuntimeProfile { Id = "openagent-pi", Provider = "Pi", TurnTimeoutSeconds = 30 }
        }, new TurnContext { TenantId = "tenant", UserId = "user", ConversationId = "cancel-conversation", TraceId = "fixture-cancel" },
            "Platform agent instructions", [new("user", "Start a cancellable request")], []);

        using CancellationTokenSource cancellation = new(TimeSpan.FromSeconds(15));
        Task reading = ReadUntilCompletionAsync();
        await started.Task.WaitAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));

        async Task ReadUntilCompletionAsync()
        {
            await foreach (AgentStreamEvent _ in runtime.RunAsync(invocation, cancellation.Token)) { }
        }
    }

    private static string[] ToolNames(JsonElement request) => request.TryGetProperty("tools", out JsonElement tools)
        ? tools.EnumerateArray().Select(tool => tool.GetProperty("function").GetProperty("name").GetString()!).ToArray()
        : [];

    private sealed class PiAdapterTheoryAttribute : TheoryAttribute
    {
        public PiAdapterTheoryAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENAGENT_TEST_PI_ACP")))
                Skip = "Requires the pinned openma-pi-acp adapter.";
        }
    }

    private sealed class PiAdapterFactAttribute : FactAttribute
    {
        public PiAdapterFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENAGENT_TEST_PI_ACP")))
                Skip = "Requires the pinned openma-pi-acp adapter.";
        }
    }
}
