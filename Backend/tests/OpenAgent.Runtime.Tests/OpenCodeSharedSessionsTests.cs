using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Runtime.OpenCode;
using Xunit;

namespace OpenAgent.Runtime.Tests;

[Collection(RealOpenCodeCollection.Name)]
public sealed class OpenCodeSharedSessionsTests
{
    [OpenCodeFact]
    public async Task ParallelConversations_ShareProcessAndKeepToolAndFileScopesSeparate()
    {
        TaskCompletionSource arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int prompts = 0;
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, body) =>
        {
            string scope = body.GetRawText().Contains("first-prompt", StringComparison.Ordinal) ? "first" : "second";
            JsonElement[] results = body.GetProperty("messages").EnumerateArray()
                .Where(message => message.GetProperty("role").GetString() == "tool").ToArray();
            if (results.Length > 0)
            {
                Assert.Contains(scope + "-tool", results[0].GetRawText());
                await ModelFixture.TextAsync(context, scope + "-answer");
                return;
            }

            if (Interlocked.Increment(ref prompts) == 2) arrived.TrySetResult();
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(20), context.RequestAborted);
            Assert.True(body.TryGetProperty("tools", out JsonElement advertisedTools), body.GetRawText());
            string name = advertisedTools.EnumerateArray()
                .Select(tool => tool.GetProperty("function").GetProperty("name").GetString()!)
                .Single(tool => tool.EndsWith("_scope", StringComparison.Ordinal));
            await ModelFixture.ChunkAsync(context, new
            {
                role = "assistant",
                tool_calls = new[] { new { index = 0, id = scope, type = "function", function = new { name, arguments = "{}" } } }
            }, "tool_calls");
        });
        await using RuntimeFixture runtime = new(model.Endpoint, config =>
        {
            config["OpenCode:SharedSessionsPerProcess"] = "2";
            config["OpenCode:KeepAliveSeconds"] = "60";
        });
        Task<List<AgentStreamEvent>> Start(string scope) => runtime.CollectAsync(runtime.Request with
        {
            Turn = runtime.Request.Turn with { ConversationId = scope },
            Messages = [new("user", scope + "-prompt")],
            HistoryCheckpoint = "initial",
            CommitAsync = _ => Task.FromResult<string?>("committed"),
            Tools = [new RuntimeTool("scope", "Current scope", """{"type":"object","properties":{}}""",
                (_, _) => Task.FromResult(scope + "-tool"))],
            PrepareFilesAsync = async (files, ct) =>
            {
                const string path = "outputs/deliverable.txt";
                byte[] expected = Encoding.UTF8.GetBytes(scope);
                RuntimeFile file = new(scope, "deliverable.txt", "text/plain", expected.Length,
                    Convert.ToHexStringLower(SHA256.HashData(expected)));
                RuntimeWorkspaceFile output = await files.RestoreAsync(file, path,
                    (stream, cancel) => stream.WriteAsync(expected, cancel).AsTask(), ct);
                return new RuntimeFilePreparation([], new MemoryStream())
                {
                    Outputs = [output],
                    SaveOutputsAsync = async cancel =>
                    {
                        Assert.Equal(path, Assert.Single(files.EnumerateOutputPaths()));
                        await using RuntimeOutputFile snapshot = await files.SnapshotAsync(path, 100, cancel);
                        using MemoryStream bytes = new();
                        await snapshot.Content.CopyToAsync(bytes, cancel);
                        Assert.Equal(expected, bytes.ToArray());
                    }
                };
            }
        });

        List<AgentStreamEvent>[] results = await Task.WhenAll(Start("first"), Start("second"));
        Assert.Equal("first-answer", Text(results[0]));
        Assert.Equal("second-answer", Text(results[1]));
        Assert.Equal(1, runtime.Provider.GetRequiredService<OpenCodeSharedProcessKeeper>().KeptCount);
        Assert.Equal(0, runtime.Keeper.KeptCount);
        Assert.Equal(2, Directory.EnumerateFiles(runtime.Root, "committed-session.json", SearchOption.AllDirectories).Count());
    }

    [OpenCodeTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Checkpoints_RestoreEachConversationAfterEngineRestartAndEnablingSharing(bool startExclusive)
    {
        string durable = Path.Combine(Path.GetTempPath(), "acp-shared-restart-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using ModelFixture model = await ModelFixture.StartAsync((context, body) =>
            {
                string request = body.GetRawText();
                string prompt = body.GetProperty("messages").EnumerateArray()
                    .Last(message => message.GetProperty("role").GetString() == "user").GetProperty("content").ToString();
                bool followUp = prompt.Contains("next-", StringComparison.Ordinal);
                string prefix = followUp ? "next-" : "start-";
                string scope = prompt.Contains(prefix + "a", StringComparison.Ordinal) ? "a" : "b";
                Assert.Contains(prefix + scope, prompt);
                if (followUp)
                {
                    Assert.Contains("initial-answer-" + scope, request);
                    Assert.DoesNotContain("initial-answer-" + (scope == "a" ? "b" : "a"), request);
                    Assert.DoesNotContain("openagent://conversation/history", request);
                    return ModelFixture.TextAsync(context, "next-answer-" + scope);
                }
                return ModelFixture.TextAsync(context, "initial-answer-" + scope);
            });

            async Task<Dictionary<string, string>> RoundAsync(bool followUp)
            {
                await using RuntimeFixture runtime = new(model.Endpoint, config =>
                {
                    config["OpenCode:SharedSessionsPerProcess"] = startExclusive && !followUp ? "1" : "2";
                    config["OpenCode:SessionStateRoot"] = durable;
                });
                Task<List<AgentStreamEvent>> Start(string scope) => runtime.CollectAsync(runtime.Request with
                {
                    Turn = runtime.Request.Turn with { ConversationId = scope },
                    HistoryCheckpoint = followUp ? "one" : "initial",
                    CommitAsync = _ => Task.FromResult<string?>(followUp ? "two" : "one"),
                    Messages = followUp
                        ? [new("user", "start-" + scope), new("assistant", "initial-answer-" + scope), new("user", "next-" + scope)]
                        : [new("user", "start-" + scope)]
                });
                List<AgentStreamEvent>[] turns = await Task.WhenAll(Start("a"), Start("b"));
                Assert.Equal(followUp ? "next-answer-a" : "initial-answer-a", Text(turns[0]));
                Assert.Equal(followUp ? "next-answer-b" : "initial-answer-b", Text(turns[1]));
                Dictionary<string, string> ids = [];
                List<string?> sharedKeys = [];
                foreach (string path in Directory.EnumerateFiles(durable, "committed-session.json", SearchOption.AllDirectories))
                {
                    var snapshot = JsonSerializer.Deserialize<OpenCodeSessionState.Snapshot>(await File.ReadAllTextAsync(path))!;
                    ids.Add(path, snapshot.SessionId);
                    sharedKeys.Add(snapshot.SharedKey);
                }
                Assert.Equal(2, ids.Count);
                Assert.Equal(2, ids.Values.Distinct().Count());
                string? sharedKey = Assert.Single(sharedKeys.Distinct());
                if (startExclusive) Assert.Null(sharedKey);
                else Assert.NotNull(sharedKey);
                return ids;
            }

            Dictionary<string, string> first = await RoundAsync(followUp: false);
            Dictionary<string, string> next = await RoundAsync(followUp: true);
            Assert.Equal(first.OrderBy(item => item.Key), next.OrderBy(item => item.Key));
        }
        finally
        {
            if (Directory.Exists(durable)) Directory.Delete(durable, recursive: true);
        }
    }

    [OpenCodeFact]
    public async Task CheckpointFailure_DoesNotDrainSharedProcessWhileSiblingIsRunning()
    {
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, body) =>
        {
            string prompt = body.GetProperty("messages").GetRawText();
            if (prompt.Contains("sibling-request", StringComparison.Ordinal))
            {
                started.TrySetResult();
                await finish.Task.WaitAsync(context.RequestAborted);
                await ModelFixture.TextAsync(context, "sibling completed");
                return;
            }
            if (prompt.Contains("follow-up", StringComparison.Ordinal))
            {
                Assert.Contains("openagent://conversation/history", prompt);
                Assert.Contains("saved answer", prompt);
                await ModelFixture.TextAsync(context, "history restored");
                return;
            }
            await ModelFixture.TextAsync(context, "saved answer");
        });
        await using RuntimeFixture runtime = new(model.Endpoint, config => config["OpenCode:SharedSessionsPerProcess"] = "2");
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        RuntimeInvocation request = runtime.Request with
        {
            HistoryCheckpoint = "initial",
            CommitAsync = _ => Task.FromResult<string?>("committed")
        };
        Task<List<AgentStreamEvent>> sibling = runtime.CollectAsync(request with
        {
            Turn = request.Turn with { ConversationId = "sibling" },
            Messages = [new("user", "sibling-request")]
        }, timeout.Token);
        try
        {
            await started.Task.WaitAsync(timeout.Token);
            string siblingHome = Assert.Single(Directory.GetDirectories(runtime.Root, "p-*", SearchOption.AllDirectories));
            string? manifest = null;
            var first = await runtime.CollectAsync(request with
            {
                CommitAsync = _ =>
                {
                    string home = Assert.Single(Directory.GetDirectories(runtime.Root, "p-*", SearchOption.AllDirectories),
                        path => path != siblingHome);
                    manifest = Path.Combine(Path.GetDirectoryName(home)!, "committed-session.json");
                    Directory.CreateDirectory(manifest);
                    return Task.FromResult<string?>("first");
                }
            }, timeout.Token);
            Assert.Equal("saved answer", Text(first));
            Assert.NotNull(manifest);
            Directory.Delete(manifest);
            var followUp = await runtime.CollectAsync(request with
            {
                HistoryCheckpoint = "first",
                Messages = [new("user", "hello"), new("assistant", "saved answer"), new("user", "follow-up")]
            }, timeout.Token);
            Assert.Equal("history restored", Text(followUp));
            Assert.False(sibling.IsCompleted);
        }
        finally
        {
            finish.TrySetResult();
        }
        Assert.Equal("sibling completed", Text(await sibling));
    }

    [OpenCodeFact]
    public async Task CancelledConversation_DoesNotAbortSiblingTurn()
    {
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource sibling = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource cancel = new();
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, body) =>
        {
            if (body.GetRawText().Contains("cancel-this", StringComparison.Ordinal))
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, context.RequestAborted);
            }
            else
            {
                sibling.TrySetResult();
                await finish.Task.WaitAsync(TimeSpan.FromSeconds(20), context.RequestAborted);
                await ModelFixture.TextAsync(context, "sibling completed");
            }
        });
        await using RuntimeFixture runtime = new(model.Endpoint, config => config["OpenCode:SharedSessionsPerProcess"] = "2");
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        using CancellationTokenSource cancelledTurn = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token, timeout.Token);
        Task<List<AgentStreamEvent>> a = runtime.CollectAsync(runtime.Request with
        {
            Messages = [new("user", "cancel-this")],
            HistoryCheckpoint = "initial",
            CommitAsync = _ => Task.FromResult<string?>("committed")
        }, cancelledTurn.Token);
        Task<List<AgentStreamEvent>> b = runtime.CollectAsync(runtime.Request with
        {
            Turn = runtime.Request.Turn with { ConversationId = "sibling" },
            Messages = [new("user", "wait-then-complete")],
            HistoryCheckpoint = "initial",
            CommitAsync = _ => Task.FromResult<string?>("committed")
        }, timeout.Token);
        try
        {
            await Task.WhenAll(started.Task, sibling.Task).WaitAsync(timeout.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a.WaitAsync(timeout.Token));
            Assert.False(b.IsCompleted);
        }
        finally
        {
            finish.TrySetResult();
        }
        Assert.Equal("sibling completed", Text(await b.WaitAsync(timeout.Token)));
    }

    [OpenCodeFact]
    public async Task FullSharedPool_ReclaimsIdleInstanceFromAnotherUser()
    {
        await using ModelFixture model = await ModelFixture.StartAsync((context, _) => ModelFixture.TextAsync(context, "answer"));
        await using RuntimeFixture runtime = new(model.Endpoint, config =>
        {
            config["OpenCode:SharedSessionsPerProcess"] = "2";
            config["OpenCode:MaxSharedProcesses"] = "1";
            config["OpenCode:KeepAliveSeconds"] = "60";
        });
        RuntimeInvocation request = runtime.Request with
        {
            HistoryCheckpoint = "initial",
            CommitAsync = _ => Task.FromResult<string?>("committed")
        };
        await runtime.CollectAsync(request);
        string root = Path.Combine(runtime.Root, "durable", OpenCodeSharedSessionStore.RootName);
        string original = Assert.Single(Directory.EnumerateDirectories(root));
        await runtime.CollectAsync(request with { Turn = runtime.Request.Turn with { UserId = "other-user" } });
        Assert.False(Directory.Exists(Path.Combine(original, ".state", "config")));
        Assert.True(Directory.Exists(Path.Combine(original, ".state", "data")));
        Assert.Equal(1, runtime.Provider.GetRequiredService<OpenCodeSharedProcessKeeper>().KeptCount);
        Assert.Equal(0, runtime.Keeper.KeptCount);
    }

    [OpenCodeFact]
    public async Task MemoryLimitConfigured_KeepsExclusiveProcessesBecausePoolLimitsCannotAttributeOneTask()
    {
        // #349：memory.max 是进程级限额，共享进程内多任务无法归因到单个任务；配置限额后
        // 同一身份不再走共享池。CPU 配额（限速性质）与共享池兼容，不参与该判定。
        await using ModelFixture model = await ModelFixture.StartAsync((context, _) => ModelFixture.TextAsync(context, "answer"));
        await using RuntimeFixture runtime = new(model.Endpoint, config =>
        {
            config["OpenCode:SharedSessionsPerProcess"] = "2";
            config["OpenCode:MemoryLimitMegabytes"] = "1024";
        });
        RuntimeInvocation request = runtime.Request with
        {
            HistoryCheckpoint = "initial",
            CommitAsync = _ => Task.FromResult<string?>("committed")
        };
        await runtime.CollectAsync(request);
        await runtime.CollectAsync(request);

        Assert.Equal(0, runtime.Provider.GetRequiredService<OpenCodeSharedProcessKeeper>().KeptCount);
    }

    private static string Text(IEnumerable<AgentStreamEvent> events) =>
        string.Concat(events.Where(item => item.Type == AgentStreamEventType.Content).Select(item => item.Content));
}
