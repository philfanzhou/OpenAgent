using OpenAgent.Runtime.OpenCode;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Contracts.Security;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace OpenAgent.Runtime.Tests;

/// <summary>进程保活复用：追问轮次命中同会话、同启动身份的空闲进程，冷启动只在窗口外支付。</summary>
[Collection(RealOpenCodeCollection.Name)]
public sealed class OpenCodeKeepAliveTests
{
    [Theory]
    [InlineData("WorkspaceRoot")]
    [InlineData("SessionStateRoot")]
    public async Task RunAsync_InvalidStorageRoot_ReportsSettingWithoutExposingPath(string option)
    {
        string file = Path.GetTempFileName();
        try
        {
            await using RuntimeFixture runtime = new("http://127.0.0.1:1", settings =>
            {
                settings["OpenCode:Executable"] = "opencode";
                settings["OpenCode:" + option] = file;
            });
            AgentException error = await Assert.ThrowsAsync<AgentException>(() =>
                runtime.CollectAsync(runtime.Request with { HistoryCheckpoint = "checkpoint" }));

            Assert.Equal(AgentErrorCode.ConfigurationError, error.ErrorCode);
            Assert.Contains("OpenCode:" + option, error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(file, error.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [OpenCodeTheory]
    [InlineData("missing")]
    [InlineData("rejected")]
    [InlineData("newer")]
    public async Task UnusableNativeSession_ReplaysPlatformHistory(string nativeState)
    {
        string durable = Path.Combine(Path.GetTempPath(), "acp-native-fallback-" + Guid.NewGuid().ToString("N"));
        int round = 0;
        try
        {
            await using ModelFixture model = await ModelFixture.StartAsync((context, request) =>
            {
                if (round == 2) Assert.Contains("openagent://conversation/history", request.GetRawText());
                return ModelFixture.TextAsync(context, "answer");
            });
            for (round = 1; round <= 2; round++)
            {
                await using RuntimeFixture runtime = new(model.Endpoint, config => config["OpenCode:SessionStateRoot"] = durable);
                await runtime.CollectAsync(runtime.Request with
                {
                    HistoryCheckpoint = "checkpoint-" + (round - 1),
                    CommitAsync = _ => Task.FromResult<string?>("checkpoint-" + round),
                    Messages = round == 1 ? [new("user", "first")]
                        : [new("user", "first"), new("assistant", "answer"), new("user", "continue")]
                });
                if (round != 1) continue;
                string manifest = Assert.Single(Directory.GetFiles(durable, "committed-session.json", SearchOption.AllDirectories));
                if (nativeState == "missing")
                {
                    File.Delete(manifest);
                }
                else
                {
                    var state = JsonSerializer.Deserialize<OpenCodeSessionState.Snapshot>(await File.ReadAllTextAsync(manifest))!;
                    Assert.NotNull(state.RuntimeMajor);
                    var modified = nativeState == "newer" ? state with { RuntimeMajor = int.MaxValue }
                        : state with { SessionId = "ses_missing" };
                    await File.WriteAllTextAsync(manifest, JsonSerializer.Serialize(modified));
                }
            }
        }
        finally
        {
            if (Directory.Exists(durable)) Directory.Delete(durable, recursive: true);
        }
    }

    [OpenCodeTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutoCompaction_AfterColdRestart_RetainsNativeCompressedContext(bool shared)
    {
        string durable = Path.Combine(Path.GetTempPath(), "acp-auto-compaction-" + Guid.NewGuid().ToString("N"));
        int round = 0;
        int summaries = 0;
        int generations = 0;
        List<AgentStreamEvent> compactions = [];
        try
        {
            await using ModelFixture model = await ModelFixture.StartAsync(async (context, request) =>
            {
                int generation = ++generations;
                if (ModelFixture.CompactionSummary(request, "retained-summary-native") is { } summary)
                {
                    summaries++;
                    await ModelFixture.TextAsync(context, summary);
                    return;
                }
                if (round == 3)
                {
                    Assert.Contains("retained-summary-native", request.GetRawText());
                    Assert.DoesNotContain("openagent://conversation/history", request.GetRawText());
                }
                context.Response.ContentType = "text/event-stream";
                await context.Response.WriteAsync("data: " + JsonSerializer.Serialize(new
                {
                    id = "local", @object = "chat.completion.chunk", created = 1, model = "fixture",
                    choices = new[] { new { index = 0, delta = new { role = "assistant", content = "answer-" + round }, finish_reason = "stop" } },
                    usage = new { prompt_tokens = generation == 1 ? 95000 : 100, completion_tokens = 10, total_tokens = generation == 1 ? 95010 : 110 }
                }) + "\n\ndata: [DONE]\n\n");
            });
            for (round = 1; round <= 3; round++)
            {
                await using RuntimeFixture runtime = new(model.Endpoint, config =>
                {
                    config["OpenCode:SessionStateRoot"] = durable;
                    config["OpenCode:SharedSessionsPerProcess"] = shared ? "2" : "1";
                });
                List<AgentStreamEvent> events = await runtime.CollectAsync(runtime.Request with
                {
                    HistoryCheckpoint = "checkpoint-" + (round - 1),
                    CommitAsync = _ => Task.FromResult<string?>("checkpoint-" + round),
                    Messages = [new("user", round == 1 ? new string('h', 256 * 1024) + " first question" : "continue")]
                });
                Assert.Empty(Directory.GetFiles(durable, "compaction-export-*", SearchOption.AllDirectories));
                compactions.AddRange(events.Where(item => item.Type == AgentStreamEventType.Compaction));
                Assert.EndsWith("answer-" + round, Text(events));
            }
            Assert.True(summaries > 0);
            Assert.Contains("retained-summary-native",
                Assert.Single(compactions, item => item.Compaction?.Status == "Succeeded").Compaction?.Summary);
        }
        finally
        {
            if (Directory.Exists(durable)) Directory.Delete(durable, recursive: true);
        }
    }

    [OpenCodeFact]
    public async Task CommittedSession_AfterEngineAndProcessRestart_RestoresNativeHistory()
    {
        string durable = Path.Combine(Path.GetTempPath(), "acp-durable-restart-" + Guid.NewGuid().ToString("N"));
        int round = 0;
        try
        {
            await using ModelFixture model = await ModelFixture.StartAsync((context, request) =>
            {
                if (round == 2)
                {
                    Assert.Contains("native-answer-first", request.GetRawText());
                    Assert.DoesNotContain("openagent://conversation/history", request.GetRawText());
                }
                return ModelFixture.TextAsync(context, round == 1 ? "native-answer-first" : "native-answer-second");
            });
            for (round = 1; round <= 2; round++)
            {
                // New DI container, process keeper and harness process on every turn.
                await using RuntimeFixture runtime = new(model.Endpoint, config => config["OpenCode:SessionStateRoot"] = durable);
                List<AgentStreamEvent> events = await runtime.CollectAsync(runtime.Request with
                {
                    HistoryCheckpoint = round == 1 ? "initial" : "committed-first",
                    CommitAsync = _ => Task.FromResult<string?>(round == 1 ? "committed-first" : "committed-second"),
                    Messages = round == 1 ? [new("user", "first question")]
                        : [new("user", "first question"), new("assistant", "native-answer-first"), new("user", "follow up")]
                });
                Assert.Equal(round == 1 ? "native-answer-first" : "native-answer-second", Text(events));
                Assert.Equal(0, runtime.Keeper.KeptCount);
                Assert.Single(Directory.GetFiles(durable, "committed-session.json", SearchOption.AllDirectories));
            }
        }
        finally
        {
            if (Directory.Exists(durable)) Directory.Delete(durable, recursive: true);
        }
    }

    [OpenCodeFact]
    public async Task KeptAliveProcess_DoesNotRunBackgroundConfigDependencyInstall()
    {
        await using ModelFixture model = await ModelFixture.StartAsync((context, _) => ModelFixture.TextAsync(context, "answer"));
        await using RuntimeFixture runtime = new(model.Endpoint, config => config["OpenCode:KeepAliveSeconds"] = "300");
        await runtime.CollectAsync(runtime.Request);
        string home = Assert.Single(Directory.GetDirectories(runtime.Root, "p-*", SearchOption.AllDirectories));

        // 未处理时 npm 缓存从进程启动起开始下载，node_modules 在启动后约 18–49 秒写入。
        await Task.Delay(TimeSpan.FromSeconds(30));

        Assert.Equal(1, runtime.Keeper.KeptCount);
        Assert.Empty(Directory.GetDirectories(home, "_cacache", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetDirectories(home, "@opencode-ai", SearchOption.AllDirectories));
    }

    [Fact]
    public void Identity_IsStableAndSensitiveToLaunchDifferences()
    {
        RuntimeInvocation invocation = Invocation(instructions: "同一指令");
        OpenCodeLaunchSpec spec = new("opencode", ["acp"]);
        string identity = OpenCodeProcess.Identity(spec, invocation, []);
        Assert.Equal(identity, OpenCodeProcess.Identity(spec, invocation, []));
        // 宿主放行的原生工具属于启动身份：改动后不得复用旧权限的保活进程。
        Assert.NotEqual(identity, OpenCodeProcess.Identity(spec, invocation, ["read", "write"]));
        Assert.NotEqual(identity, OpenCodeProcess.Identity(spec, invocation with { Instructions = "指令变了" }, []));
        Assert.NotEqual(identity, OpenCodeProcess.Identity(spec, invocation with
        {
            Profile = new AgentRuntimeProfile
            {
                AgentId = "test",
                Config = new AgentConfig(),
                Model = new LlmConfig { ModelId = "fixture", Endpoint = "https://other.test/v1", ApiKey = "local-test", ContextTokens = 100000, Temperature = 0.7 }
            }
        }, []));
        Assert.NotEqual(identity, OpenCodeProcess.Identity(spec, invocation with { McpServers = [new("extra", "http://127.0.0.1:9/mcp", "http")] }, []));
        RuntimeInvocation withServer = invocation with { McpServers = [new("extra", "http://127.0.0.1:9/mcp", "http")] };
        Assert.NotEqual(OpenCodeProcess.Identity(spec, withServer, []), OpenCodeProcess.Identity(spec,
            withServer with { McpServers = [new("extra", "http://127.0.0.1:10/mcp", "http")] }, []));

        invocation.Profile.Model.Modality = ModelModality.Multimodal;
        Assert.Equal(identity, OpenCodeProcess.Identity(spec, invocation, []));
    }

    [OpenCodeTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedModelModality_RestartsProcessAndResumesCommittedSession(bool shared)
    {
        const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC";
        bool followUp = false;
        await using ModelFixture model = await ModelFixture.StartAsync((context, request) =>
        {
            string body = request.GetRawText();
            if (followUp)
            {
                Assert.Contains("first-answer", body);
                Assert.DoesNotContain("openagent://conversation/history", body);
                Assert.Contains("data:image/png;base64,", body);
            }
            return ModelFixture.TextAsync(context, followUp ? "image-answer" : "first-answer");
        });
        await using RuntimeFixture runtime = new(model.Endpoint, settings =>
        {
            settings["OpenCode:KeepAliveSeconds"] = "120";
            settings["OpenCode:SharedSessionsPerProcess"] = shared ? "2" : "1";
        });
        await runtime.CollectAsync(runtime.Request with
        {
            HistoryCheckpoint = "initial",
            CommitAsync = _ => Task.FromResult<string?>("first")
        });
        string manifest = Assert.Single(Directory.GetFiles(runtime.Root, "committed-session.json", SearchOption.AllDirectories));
        var before = JsonSerializer.Deserialize<OpenCodeSessionState.Snapshot>(await File.ReadAllTextAsync(manifest))!;
        Assert.Equal(shared, before.SharedKey is not null);
        string marker = Path.Combine(Path.GetDirectoryName(manifest)!, before.Home, "workspace", "marker.txt");
        await File.WriteAllTextAsync(marker, "original workspace");

        followUp = true;
        runtime.Request.Profile.Model.Modality = ModelModality.Multimodal;
        List<AgentStreamEvent> events = await runtime.CollectAsync(runtime.Request with
        {
            HistoryCheckpoint = "first",
            CommitAsync = _ => Task.FromResult<string?>("second"),
            Messages = [new("user", "hello"), new("assistant", "first-answer"),
                new("user", "look at this", [new("image/png", Convert.FromBase64String(png))])]
        });
        var after = JsonSerializer.Deserialize<OpenCodeSessionState.Snapshot>(await File.ReadAllTextAsync(manifest))!;
        Assert.Equal("image-answer", Text(events));
        Assert.Equal(before.SessionId, after.SessionId);
        Assert.Equal(before.SharedKey, after.SharedKey);
        Assert.Equal("original workspace", await File.ReadAllTextAsync(marker));
    }

    [OpenCodeFact]
    public async Task FollowUpTurn_ReusesKeptProcessAcrossIdleWindow()
    {
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, request) =>
        {
            JsonElement content = request.GetProperty("messages").EnumerateArray()
                .Last(message => message.GetProperty("role").GetString() == "user")
                .GetProperty("content");
            string joined = content.ValueKind == JsonValueKind.String
                ? content.GetString() ?? string.Empty
                : string.Concat(content.EnumerateArray().Select(part => part.GetProperty("text").GetString() ?? string.Empty));
            await ModelFixture.TextAsync(context, joined.Contains("追问") ? "追问已回答" : "首轮已回答");
        });
        await using RuntimeFixture runtime = new(model.Endpoint, settings => settings["OpenCode:KeepAliveSeconds"] = "120");
        List<AgentStreamEvent> first = await runtime.CollectAsync(runtime.Request);
        Assert.Equal("首轮已回答", Text(first));
        Assert.Equal(1, runtime.Keeper.KeptCount);
        Assert.Equal(0, runtime.Keeper.ReusedCount);
        string workspace = Assert.Single(Directory.GetDirectories(runtime.Root, "workspace", SearchOption.AllDirectories));
        await File.WriteAllTextAsync(Path.Combine(workspace, "marker.txt"), "first turn");
        List<AgentStreamEvent> second = await runtime.CollectAsync(runtime.Request with { Messages = [new("user", "请追问")] });
        Assert.Equal("追问已回答", Text(second));
        Assert.Equal(1, runtime.Keeper.ReusedCount);
        Assert.Equal(1, runtime.Keeper.KeptCount);
        AgentStreamEvent started = Assert.Single(second.Where(item => item.Type == AgentStreamEventType.RuntimeStarted));
        Assert.False(string.IsNullOrWhiteSpace(started.Runtime?.AgentVersion));
        Assert.Equal(workspace, Assert.Single(Directory.GetDirectories(runtime.Root, "workspace", SearchOption.AllDirectories)));
        Assert.Equal("first turn", await File.ReadAllTextAsync(Path.Combine(workspace, "marker.txt")));
        // 宿主释放时销毁保活进程并回收进程主目录。
        await runtime.Provider.DisposeAsync();
        Assert.Empty(Directory.GetDirectories(runtime.Root, "p-*", SearchOption.AllDirectories));
    }

    [OpenCodeFact]
    public async Task DifferentConversationOwner_DoesNotShareKeptProcess()
    {
        await using ModelFixture model = await ModelFixture.StartAsync((context, request) => ModelFixture.TextAsync(context, "ok"));
        await using RuntimeFixture runtime = new(model.Endpoint, settings => settings["OpenCode:KeepAliveSeconds"] = "120");
        await runtime.CollectAsync(runtime.Request);
        Assert.Equal(1, runtime.Keeper.KeptCount);
        await runtime.CollectAsync(runtime.Request with
        {
            Turn = new TurnContext { TenantId = "tenant", UserId = "user", TraceId = "trace-2", ConversationId = "conversation-2" }
        });
        Assert.Equal(0, runtime.Keeper.ReusedCount);
        Assert.Equal(2, runtime.Keeper.KeptCount);
        await runtime.Provider.DisposeAsync();
        Assert.Empty(Directory.GetDirectories(runtime.Root, "p-*", SearchOption.AllDirectories));
    }

    [OpenCodeFact]
    public async Task FailedTurn_IsNotKeptForReuse()
    {
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, request) =>
        {
            context.Response.StatusCode = 401;
            await context.Response.WriteAsync("remote-secret-must-not-be-saved");
        });
        await using RuntimeFixture runtime = new(model.Endpoint, settings => settings["OpenCode:KeepAliveSeconds"] = "120");
        await Assert.ThrowsAsync<AgentException>(() => runtime.CollectAsync(runtime.Request));
        Assert.Equal(0, runtime.Keeper.KeptCount);
        runtime.AssertWorkspacesReleased();
    }

    [OpenCodeFact]
    public async Task IdleKeptProcess_IsSweptAfterKeepAliveWindow()
    {
        await using ModelFixture model = await ModelFixture.StartAsync((context, request) => ModelFixture.TextAsync(context, "ok"));
        await using RuntimeFixture runtime = new(model.Endpoint, settings => settings["OpenCode:KeepAliveSeconds"] = "1");
        await runtime.CollectAsync(runtime.Request);
        Assert.Equal(1, runtime.Keeper.KeptCount);
        for (int attempt = 0; attempt < 100 && runtime.Keeper.KeptCount > 0; attempt++)
        {
            await Task.Delay(200);
        }
        Assert.Equal(0, runtime.Keeper.KeptCount);
        // 出池后的销毁（进程退出 + 主目录删除）在计数归零后异步完成，以目录清理为准。
        for (int attempt = 0; attempt < 100 && Directory.GetDirectories(runtime.Root, "p-*", SearchOption.AllDirectories).Length > 0; attempt++)
        {
            await Task.Delay(200);
        }
        Assert.Empty(Directory.GetDirectories(runtime.Root, "p-*", SearchOption.AllDirectories));
        // 过期后重建进程而不是复用。
        List<AgentStreamEvent> second = await runtime.CollectAsync(runtime.Request);
        Assert.Equal("ok", Text(second));
        Assert.Equal(0, runtime.Keeper.ReusedCount);
    }

    [OpenCodeFact]
    public async Task KeepAliveDisabled_DestroysProcessEachTurn()
    {
        await using ModelFixture model = await ModelFixture.StartAsync((context, request) => ModelFixture.TextAsync(context, "ok"));
        await using RuntimeFixture runtime = new(model.Endpoint);
        await runtime.CollectAsync(runtime.Request);
        await runtime.CollectAsync(runtime.Request);
        Assert.Equal(0, runtime.Keeper.KeptCount);
        Assert.Equal(0, runtime.Keeper.ReusedCount);
        runtime.AssertWorkspacesReleased();
    }

    [OpenCodeFact]
    public async Task SessionLimit_RetiresProcessInsteadOfReusing()
    {
        await using ModelFixture model = await ModelFixture.StartAsync((context, request) => ModelFixture.TextAsync(context, "ok"));
        await using RuntimeFixture runtime = new(model.Endpoint, settings =>
        {
            settings["OpenCode:KeepAliveSeconds"] = "120";
            settings["OpenCode:MaxSessionsPerProcess"] = "1";
        });
        await runtime.CollectAsync(runtime.Request);
        Assert.Equal(0, runtime.Keeper.KeptCount);
        List<AgentStreamEvent> second = await runtime.CollectAsync(runtime.Request);
        Assert.Equal("ok", Text(second));
        Assert.Equal(0, runtime.Keeper.ReusedCount);
    }

    [OpenCodeFact]
    public async Task FollowUpTurn_RotatesToolsThroughReusedProcess()
    {
        int step = 0;
        string? firstTurnArgument = null;
        string? secondTurnArgument = null;
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, request) =>
        {
            JsonElement[] messages = request.GetProperty("messages").EnumerateArray().ToArray();
            if (messages.Any(message => message.GetProperty("role").GetString() == "tool"))
            {
                await ModelFixture.TextAsync(context, step == 1 ? "first done" : "second done");
                return;
            }
            step++;
            string[] names = request.GetProperty("tools").EnumerateArray()
                .Select(tool => tool.GetProperty("function").GetProperty("name").GetString()!).ToArray();
            string name = Assert.Single(names, value =>
                value.EndsWith(step == 1 ? "_echo_one" : "_echo_two", StringComparison.Ordinal));
            await ModelFixture.ChunkAsync(context, new
            {
                role = "assistant",
                tool_calls = new[] { new { index = 0, id = "call-" + step, type = "function", function = new { name, arguments = "{\"text\":\"turn-" + step + "\"}" } } }
            }, "tool_calls");
        });
        await using RuntimeFixture runtime = new(model.Endpoint, settings => settings["OpenCode:KeepAliveSeconds"] = "120");
        RuntimeTool first = new("echo_one", "one", """{"type":"object","properties":{"text":{"type":"string"}}}""",
            (arguments, ct) => { firstTurnArgument = arguments["text"]?.ToString(); return Task.FromResult("first-tool-result"); });
        RuntimeTool second = new("echo_two", "two", """{"type":"object","properties":{"text":{"type":"string"}}}""",
            (arguments, ct) => { secondTurnArgument = arguments["text"]?.ToString(); return Task.FromResult("second-tool-result"); });
        List<AgentStreamEvent> firstTurn = await runtime.CollectAsync(runtime.Request with { Tools = [first] });
        Assert.Equal("first done", Text(firstTurn));
        List<AgentStreamEvent> secondTurn = await runtime.CollectAsync(runtime.Request with { Tools = [second] });
        Assert.Equal("second done", Text(secondTurn));
        Assert.Equal(1, runtime.Keeper.ReusedCount);
        Assert.Equal("turn-1", firstTurnArgument);
        Assert.Equal("turn-2", secondTurnArgument);
        Assert.Single(Directory.GetDirectories(runtime.Root, "workspace", SearchOption.AllDirectories));
    }

    [OpenCodeFact]
    public async Task ChangedSkillContent_RebuildsWorkspaceAndKeepsOriginalCopyIndependent()
    {
        string package = Path.Combine(Path.GetTempPath(), "openagent-skill-generation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(package);
        try
        {
            string entry = Path.Combine(package, "SKILL.md");
            await File.WriteAllTextAsync(entry, "---\nname: example\ndescription: Example skill\n---\nFirst version");
            await using ModelFixture model = await ModelFixture.StartAsync((context, request) => ModelFixture.TextAsync(context, "ok"));
            await using RuntimeFixture runtime = new(model.Endpoint, settings => settings["OpenCode:KeepAliveSeconds"] = "120");
            RuntimeInvocation request = runtime.Request with { Skills = [new("example", package)] };
            await runtime.CollectAsync(request);
            string original = Assert.Single(Directory.GetDirectories(runtime.Root, "workspace", SearchOption.AllDirectories));
            await File.WriteAllTextAsync(entry, "---\nname: example\ndescription: Example skill\n---\nSecond version");
            Assert.Contains("First version", await File.ReadAllTextAsync(Path.Combine(original, ".opencode", "skills", "example", "SKILL.md")));
            await runtime.CollectAsync(request);
            Assert.Equal(0, runtime.Keeper.ReusedCount);
            Assert.False(Directory.Exists(original));
            string updated = Assert.Single(Directory.GetDirectories(runtime.Root, "workspace", SearchOption.AllDirectories));
            Assert.Contains("Second version", await File.ReadAllTextAsync(Path.Combine(updated, ".opencode", "skills", "example", "SKILL.md")));
        }
        finally
        {
            Directory.Delete(package, recursive: true);
        }
    }

    [OpenCodeFact]
    public async Task CancelledFollowUp_DestroysAcquiredProcessAndWorkspace()
    {
        int requests = 0;
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, request) =>
        {
            if (Interlocked.Increment(ref requests) == 1)
            {
                await ModelFixture.TextAsync(context, "ok");
                return;
            }
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, context.RequestAborted); }
            catch (OperationCanceledException) { }
        });
        await using RuntimeFixture runtime = new(model.Endpoint, settings => settings["OpenCode:KeepAliveSeconds"] = "120");
        await runtime.CollectAsync(runtime.Request with
        {
            HistoryCheckpoint = "initial", CommitAsync = _ => Task.FromResult<string?>("committed")
        });
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(30));
        Task<List<AgentStreamEvent>> followUp = runtime.CollectAsync(runtime.Request with { HistoryCheckpoint = "committed" }, cancel.Token);
        Task first = await Task.WhenAny(started.Task, followUp).WaitAsync(TimeSpan.FromSeconds(20));
        if (first == followUp) await followUp;
        await started.Task;
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => followUp.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal(1, runtime.Keeper.ReusedCount);
        Assert.Equal(0, runtime.Keeper.KeptCount);
        runtime.AssertWorkspacesReleased();
    }

    [OpenCodeTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommittedFollowUp_ResumesNativeHistoryAndUsesCurrentToolClosure(bool shared)
    {
        int turn = 0;
        List<int> invoked = [];
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, request) =>
        {
            JsonElement[] messages = request.GetProperty("messages").EnumerateArray().ToArray();
            int lastUser = Array.FindLastIndex(messages, message => message.GetProperty("role").GetString() == "user");
            if (messages.Skip(lastUser + 1).Any(message => message.GetProperty("role").GetString() == "tool"))
            {
                await ModelFixture.TextAsync(context, "answer-" + turn);
                return;
            }
            if (turn == 2)
            {
                Assert.Contains(messages, message => message.GetProperty("role").GetString() == "assistant"
                    && message.TryGetProperty("content", out JsonElement content) && content.ToString().Contains("answer-1", StringComparison.Ordinal));
                Assert.DoesNotContain("openagent://conversation/history", request.GetRawText());
            }
            string name = request.GetProperty("tools").EnumerateArray()
                .Select(tool => tool.GetProperty("function").GetProperty("name").GetString()!).Single();
            await ModelFixture.ChunkAsync(context, new
            {
                role = "assistant",
                tool_calls = new[] { new { index = 0, id = "echo-" + turn, type = "function", function = new { name, arguments = "{}" } } }
            }, "tool_calls");
        });
        await using RuntimeFixture runtime = new(model.Endpoint, settings =>
        {
            settings["OpenCode:KeepAliveSeconds"] = "120";
            settings["OpenCode:SharedSessionsPerProcess"] = shared ? "2" : "1";
        });
        string checkpoint = "empty";
        for (turn = 1; turn <= 2; turn++)
        {
            int current = turn;
            RuntimeTool tool = new("echo", "Echo", "{\"type\":\"object\",\"properties\":{}}", (_, _) =>
            {
                invoked.Add(current);
                return Task.FromResult("tool-" + current);
            });
            List<AgentStreamEvent> events = await runtime.CollectAsync(runtime.Request with
            {
                Tools = [tool],
                Messages = turn == 1 ? [new("user", "hello")] : [new("user", "hello"), new("assistant", "answer-1"), new("user", "continue")],
                HistoryCheckpoint = checkpoint,
                CommitAsync = _ => Task.FromResult<string?>(checkpoint = "committed-" + current)
            });
            Assert.Equal("answer-" + current, Text(events));
        }
        Assert.Equal([1, 2], invoked);
        Assert.Equal(shared ? 0 : 1, runtime.Keeper.ReusedCount);
        Assert.Equal(1, runtime.Provider.GetRequiredService<OpenCodeTurnGate>().KeptProcesses);
    }

    [OpenCodeFact]
    public async Task FailedPlatformCommit_DiscardsNativeSessionAndProcess()
    {
        await using ModelFixture model = await ModelFixture.StartAsync((context, request) => ModelFixture.TextAsync(context, "ok"));
        await using RuntimeFixture runtime = new(model.Endpoint, settings => settings["OpenCode:KeepAliveSeconds"] = "120");
        await Assert.ThrowsAsync<AgentException>(() => runtime.CollectAsync(runtime.Request with
        {
            HistoryCheckpoint = "initial",
            CommitAsync = _ => throw new InvalidOperationException("Storage rejected commit")
        }));
        Assert.Equal(0, runtime.Keeper.KeptCount);
        runtime.AssertWorkspacesReleased();
    }

    [OpenCodeTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_NativeCheckpointWriteFailsAfterCommit_DiscardsSessionAndReplaysHistory(bool shared)
    {
        int prompts = 0;
        int commits = 0;
        await using ModelFixture model = await ModelFixture.StartAsync((context, request) =>
        {
            if (++prompts == 2)
            {
                Assert.Contains("openagent://conversation/history", request.GetRawText());
                Assert.Contains("first answer", request.GetRawText());
            }
            return ModelFixture.TextAsync(context, prompts == 1 ? "first answer" : "second answer");
        });
        await using RuntimeFixture runtime = new(model.Endpoint, settings =>
        {
            settings["OpenCode:KeepAliveSeconds"] = "120";
            settings["OpenCode:SharedSessionsPerProcess"] = shared ? "2" : "1";
        });
        string durable = Path.Combine(runtime.Root, "durable");
        string? manifest = null;
        List<AgentStreamEvent> first = await runtime.CollectAsync(runtime.Request with
        {
            HistoryCheckpoint = "initial",
            CommitAsync = _ =>
            {
                commits++;
                // A directory blocks the atomic rename and file cleanup even when the tests run as root.
                string home = Assert.Single(Directory.GetDirectories(durable, "p-*", SearchOption.AllDirectories));
                manifest = Path.Combine(Path.GetDirectoryName(home)!, "committed-session.json");
                Directory.CreateDirectory(manifest);
                return Task.FromResult<string?>("first");
            }
        });

        Assert.Equal(1, commits);
        Assert.Equal("first answer", Text(first));
        Assert.Single(first, item => item.Type == AgentStreamEventType.Usage);
        Assert.Equal(shared ? 1 : 0, runtime.Provider.GetRequiredService<OpenCodeTurnGate>().KeptProcesses);
        runtime.AssertWorkspacesReleased();
        Assert.Empty(Directory.GetFiles(durable, "checkpoint-*.tmp", SearchOption.AllDirectories));

        Assert.NotNull(manifest);
        Directory.Delete(manifest);
        List<AgentStreamEvent> second = await runtime.CollectAsync(runtime.Request with
        {
            Messages = [new("user", "hello"), new("assistant", "first answer"), new("user", "continue")],
            HistoryCheckpoint = "first",
            CommitAsync = _ => Task.FromResult<string?>("second")
        });
        Assert.Equal(2, prompts);
        Assert.Equal("second answer", Text(second));
        Assert.True(File.Exists(manifest));
    }

    [OpenCodeFact]
    public async Task ChangedPlatformCheckpoint_RebuildsNativeContextWithoutOldConversation()
    {
        int turn = 0;
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, request) =>
        {
            if (turn == 2)
            {
                Assert.DoesNotContain(request.GetProperty("messages").EnumerateArray(),
                    message => message.GetProperty("role").GetString() == "assistant");
                Assert.Contains("manual-summary", request.GetRawText());
            }
            await ModelFixture.TextAsync(context, "original-answer");
        });
        await using RuntimeFixture runtime = new(model.Endpoint, settings => settings["OpenCode:KeepAliveSeconds"] = "120");
        for (turn = 1; turn <= 2; turn++)
        {
            await runtime.CollectAsync(runtime.Request with
            {
                HistoryCheckpoint = turn == 1 ? "empty" : "same-version:new-compression",
                Messages = turn == 1 ? [new("user", "hello")] : [new("assistant", "manual-summary"), new("user", "continue")],
                CommitAsync = _ => Task.FromResult<string?>("committed")
            });
        }
        Assert.Equal(1, runtime.Keeper.ReusedCount);
    }

    [OpenCodeFact]
    public async Task FollowUpAttachments_UpdateFixedWorkspaceForNativeTools()
    {
        int step = 0;
        RuntimeFixture? fixture = null;
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, request) =>
        {
            string workspace = Assert.Single(Directory.GetDirectories(fixture!.Root, "workspace", SearchOption.AllDirectories));
            Assert.Equal("input-" + ++step, await File.ReadAllTextAsync(Path.Combine(workspace, "uploads", "attachment-1.bin")));
            await ModelFixture.TextAsync(context, "ok");
        });
        await using RuntimeFixture runtime = new(model.Endpoint, settings => settings["OpenCode:KeepAliveSeconds"] = "120");
        fixture = runtime;
        for (int turn = 1; turn <= 2; turn++)
        {
            await runtime.CollectAsync(runtime.Request with
            {
                HistoryCheckpoint = "checkpoint-" + (turn - 1),
                CommitAsync = _ => Task.FromResult<string?>("checkpoint-" + turn),
                Messages = [new("user", "Read the attachment.", [new("text/plain", System.Text.Encoding.UTF8.GetBytes("input-" + turn))])]
            });
        }
        Assert.Equal(2, step);
        Assert.Equal(1, runtime.Keeper.ReusedCount);
    }

    [OpenCodeUnixTheory(requiresHarness: true)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FollowUpAttachments_RejectWorkspaceLinksWithoutWritingOutside(bool directoryLink)
    {
        string outside = Path.Combine(Path.GetTempPath(), "acp-attachment-canary-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        string canary = Path.Combine(outside, "canary.txt");
        await File.WriteAllTextAsync(canary, "unchanged");
        try
        {
            await using ModelFixture model = await ModelFixture.StartAsync((context, request) => ModelFixture.TextAsync(context, "ok"));
            await using RuntimeFixture runtime = new(model.Endpoint, settings => settings["OpenCode:KeepAliveSeconds"] = "120");
            await runtime.CollectAsync(runtime.Request);
            string workspace = Assert.Single(Directory.GetDirectories(runtime.Root, "workspace", SearchOption.AllDirectories));
            string uploads = Path.Combine(workspace, "uploads");
            if (directoryLink)
            {
                Directory.CreateSymbolicLink(uploads, outside);
            }
            else
            {
                OpenCodeWorkspace.CreatePrivateDirectory(uploads);
                File.CreateSymbolicLink(Path.Combine(uploads, "attachment-1.bin"), canary);
            }
            await Assert.ThrowsAsync<AgentException>(() => runtime.CollectAsync(runtime.Request with
            {
                Messages = [new("user", "new input", [new("text/plain", System.Text.Encoding.UTF8.GetBytes("new data"))])]
            }));
            Assert.Equal("unchanged", await File.ReadAllTextAsync(canary));
            Assert.False(File.Exists(Path.Combine(outside, "attachment-1.bin")));
            Assert.Equal(0, runtime.Keeper.KeptCount);
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [OpenCodeFact]
    public async Task FullPool_EvictsLeastRecentlyUsedConversationAndReclaimsWorkspace()
    {
        await using ModelFixture model = await ModelFixture.StartAsync((context, request) => ModelFixture.TextAsync(context, "ok"));
        await using RuntimeFixture runtime = new(model.Endpoint, settings =>
        {
            settings["OpenCode:KeepAliveSeconds"] = "300";
            settings["OpenCode:MaxKeptProcesses"] = "2";
        });
        RuntimeInvocation Conversation(string id) => runtime.Request with
        {
            Turn = runtime.Request.Turn with { ConversationId = id }
        };
        await runtime.CollectAsync(Conversation("a"));
        string first = Assert.Single(Directory.GetDirectories(runtime.Root, "workspace", SearchOption.AllDirectories));
        await runtime.CollectAsync(Conversation("b"));
        string oldest = Assert.Single(Directory.GetDirectories(runtime.Root, "workspace", SearchOption.AllDirectories).Except([first]));
        await runtime.CollectAsync(Conversation("a")); // Refresh a; b must become the eviction candidate.
        await runtime.CollectAsync(Conversation("c"));
        Assert.Equal(2, runtime.Keeper.KeptCount);
        Assert.Equal(1, runtime.Keeper.ReusedCount);
        Assert.True(Directory.Exists(first));
        Assert.False(Directory.Exists(oldest));
        await runtime.CollectAsync(Conversation("a"));
        Assert.Equal(2, runtime.Keeper.ReusedCount);
        await runtime.CollectAsync(Conversation("b")); // Evicted b requires a new process.
        Assert.Equal(2, runtime.Keeper.ReusedCount);
        Assert.Equal(2, runtime.Keeper.KeptCount);
    }

    private static RuntimeInvocation Invocation(string instructions) => new(new AgentRuntimeProfile
    {
        AgentId = "test",
        Config = new AgentConfig(),
        Model = new LlmConfig { ModelId = "fixture", Endpoint = "https://fixture.test/v1", ApiKey = "local-test", ContextTokens = 100000 }
    }, new TurnContext { TenantId = "tenant", UserId = "user", TraceId = "trace", ConversationId = "conversation" },
        instructions, [new("user", "hello")], []);

    private static string Text(IEnumerable<AgentStreamEvent> events) =>
        string.Concat(events.Where(item => item.Type == AgentStreamEventType.Content).Select(item => item.Content));

}
