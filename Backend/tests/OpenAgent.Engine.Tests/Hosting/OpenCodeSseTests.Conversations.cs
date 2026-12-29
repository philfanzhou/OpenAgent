using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenAgent.Runtime.OpenCode;
using OpenAgent.Contracts.Conversation;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>会话场景：多轮续聊、重启恢复、取消、并发、标题、进程回收与 Pi 切换。</summary>
public sealed partial class OpenCodeSseTests
{
    /// <summary>按用户消息里的标记回复对应答案；并记录每次请求的原文。</summary>
    private static Func<ModelCall, Task> EchoByMarker(List<string> prompts) => call =>
    {
        prompts.Add(call.Raw);
        string marker = call.LastUserText.Contains("SECOND", StringComparison.Ordinal) ? "second"
            : call.LastUserText.Contains("THIRD", StringComparison.Ordinal) ? "third" : "first";
        return call.TextAsync("answer-" + marker);
    };

    [ScenarioTheory]
    [Trait("TestCategory", "session"), Trait("Scenario", "CONV-16")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Scenario_Conversation_AccountMemoryClearsOldPreferences(bool sameRoot)
    {
        const string path = "/api/v1/agent/me/memory";
        List<string> prompts = [];
        await using ScenarioModel model = await ScenarioModel.StartAsync(EchoByMarker(prompts));
        await using ScenarioHost host = await StartScenarioHostAsync(model, options: new(UseSameSessionAndWorkspaceRoot: sameRoot));
        ScenarioIdentity member = Grant(host, "member");

        async Task SaveAsync(string note)
        {
            using var request = host.CreateRequest(member, HttpMethod.Put, path);
            request.Content = new StringContent(JsonSerializer.Serialize(note), System.Text.Encoding.UTF8, "application/json");
            using var response = await host.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.Equal(note, (await host.GetJsonAsync(member, path)).GetProperty("note").GetString());
        }

        using (var invalid = host.CreateRequest(member, HttpMethod.Put, path))
        {
            invalid.Content = new StringContent(JsonSerializer.Serialize("pref\0bad"), System.Text.Encoding.UTF8, "application/json");
            using var rejected = await host.Client.SendAsync(invalid);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        }
        await SaveAsync("pref-original");
        AssertCompleted(await host.StreamAsync(member, "memory", "FIRST question"), host);
        Assert.Contains("pref-original", prompts[^1]);

        AssertCompleted(await host.StreamAsync(member, "memory", "SECOND question"), host);
        Assert.Contains("answer-first", prompts[^1]);
        Assert.DoesNotContain("openagent://conversation/history", prompts[^1]);

        await SaveAsync("pref-updated");
        AssertCompleted(await host.StreamAsync(member, "memory", "THIRD question"), host);
        Assert.Contains("pref-updated", prompts[^1]);
        Assert.DoesNotContain("pref-original", prompts[^1]);
        Assert.Contains("answer-second", prompts[^1]);

        using var deleted = await host.SendAsync(member, HttpMethod.Delete, path);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        AssertCompleted(await host.StreamAsync(member, "memory", "after deletion"), host);
        Assert.DoesNotContain("pref-original", prompts[^1]);
        Assert.DoesNotContain("pref-updated", prompts[^1]);
        Assert.Contains("FIRST question", prompts[^1]);
    }

    [ScenarioFact]
    [Trait("TestCategory", "session"), Trait("Scenario", "CONV-01")]
    public async Task Scenario_Conversation_MultiTurnChatKeepsHistoryAndRuntimeTitle()
    {
        List<string> prompts = [];
        await using ScenarioModel model = await ScenarioModel.StartAsync(EchoByMarker(prompts));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        ScenarioIdentity member = Grant(host, "member");
        const string conversationId = "conv-multi";

        SseResult first = await host.StreamAsync(member, conversationId, "FIRST question");
        SseResult second = await host.StreamAsync(member, conversationId, "SECOND question");
        SseResult third = await host.StreamAsync(member, conversationId, "THIRD question");

        Assert.All(new[] { first, second, third }, result => AssertCompleted(result, host));
        string[] answers = ["answer-first", "answer-second", "answer-third"];
        Assert.Equal(answers, new[] { first.Text, second.Text, third.Text });
        ConversationRecord record = host.FindRecord(ScenarioWorld.TenantA, conversationId)!;
        Assert.Equal(ConversationStatus.Completed, record.Status);
        string[] transcript =
        [
            "user:FIRST question", "assistant:answer-first", "user:SECOND question", "assistant:answer-second",
            "user:THIRD question", "assistant:answer-third"
        ];
        Assert.Equal(transcript, record.Messages.Select(message => $"{message.Role}:{message.Content}").ToArray());
        Assert.Equal(6, record.MessageCount);
        Assert.Equal(conversationId, record.ConversationId);
        Assert.Equal("default", record.AgentId);
        // 续聊时历史对模型可见：越靠后的轮次，上下文里包含越多的前文。
        Assert.DoesNotContain("answer-first", prompts[0], StringComparison.Ordinal);
        Assert.Contains("FIRST question", prompts[1], StringComparison.Ordinal);
        Assert.Contains("answer-second", prompts[2], StringComparison.Ordinal);
        Assert.Contains("answer-first", prompts[2], StringComparison.Ordinal);
        // 运行时在后台生成的会话标题经 title_updated 下发并写入会话。
        Assert.Contains("title_updated", first.Events);
        Assert.Equal("Local test", record.Title);
        Assert.Equal("Local test", host.FindRecord(ScenarioWorld.TenantA, conversationId)!.Title);
    }

    [ScenarioFact]
    [Trait("TestCategory", "session"), Trait("Scenario", "CONV-02")]
    public async Task Scenario_Conversation_HistorySurvivesAnEngineRestart()
    {
        List<string> prompts = [];
        await using ScenarioModel model = await ScenarioModel.StartAsync(EchoByMarker(prompts));
        ScenarioHost host = await StartScenarioHostAsync(model);
        ScenarioIdentity member = Grant(host, "member");
        AssertCompleted(await host.StreamAsync(member, "conv-restart", "FIRST question before restart"), host);
        string firstEndpoint = host.Endpoint;

        host = await host.RestartAsync();
        await using (host)
        {
            // 新进程：内存里的运行时进程、缓存全部丢失，只剩会话存储与磁盘上的会话状态。
            Assert.NotEqual(firstEndpoint, host.Endpoint);
            SseResult second = await host.StreamAsync(member, "conv-restart", "SECOND question after restart");
            Assert.True(second.Frames.Count > 0, "status=" + (int)second.StatusCode + " " + second.Body);

            AssertCompleted(second, host);
            Assert.Equal("answer-second", second.Text);
            Assert.Contains("FIRST question before restart", prompts[1], StringComparison.Ordinal);
            Assert.Contains("answer-first", prompts[1], StringComparison.Ordinal);
            ConversationRecord record = host.FindRecord(ScenarioWorld.TenantA, "conv-restart")!;
            Assert.Equal(4, record.Messages.Count);
            Assert.Equal(ConversationStatus.Completed, record.Status);
        }
    }

    [ScenarioFact]
    [Trait("TestCategory", "session"), Trait("Scenario", "CONV-03")]
    public async Task Scenario_Conversation_DetailAndReconnectEndpointsServeThePersistedConversation()
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.Saying("stored-answer"));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        ScenarioIdentity member = Grant(host, "member");
        ScenarioIdentity eve = Grant(host, "eve");
        AssertCompleted(await host.StreamAsync(member, "conv-detail", "detail question with keyword pineapple"), host);

        JsonElement detail = await host.GetJsonAsync(member, "/api/v1/agent/conversations/conv-detail");
        JsonElement list = await host.GetJsonAsync(member, "/api/v1/agent/conversations");
        JsonElement search = await host.GetJsonAsync(member, "/api/v1/agent/conversations/search?keyword=pineapple");
        JsonElement miss = await host.GetJsonAsync(member, "/api/v1/agent/conversations/search?keyword=not-there");
        JsonElement eveSearch = await host.GetJsonAsync(eve, "/api/v1/agent/conversations/search?keyword=pineapple");
        using HttpResponseMessage resume = await host.SendAsync(member, HttpMethod.Get, "/api/v1/agent/conversations/conv-detail/stream");

        Assert.Equal("conv-detail", detail.GetProperty("conversationId").GetString());
        Assert.Equal((int)ConversationStatus.Completed, detail.GetProperty("status").GetInt32());
        string[] messages = ["detail question with keyword pineapple", "stored-answer"];
        Assert.Equal(messages,
            detail.GetProperty("messages").EnumerateArray().Select(message => message.GetProperty("content").GetString()).ToArray());
        JsonElement header = list.EnumerateArray().Single();
        Assert.Equal("conv-detail", header.GetProperty("conversationId").GetString());
        Assert.Equal("Local test", header.GetProperty("title").GetString());
        Assert.Single(search.EnumerateArray());
        Assert.Empty(miss.EnumerateArray());
        Assert.Empty(eveSearch.EnumerateArray());
        // 已结束的会话没有可续接的流：返回 204 而不是挂起连接。
        Assert.Equal(HttpStatusCode.NoContent, resume.StatusCode);
    }

    [ScenarioTheory]
    [Trait("TestCategory", "session"), Trait("Scenario", "CONV-07")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Scenario_Conversation_ProcessIsRecycledAfterTheTurnUnlessKeptAlive(bool noKeepAlive)
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.Saying("turn-done"));
        ScenarioOptions options = new() { NoKeepAlive = noKeepAlive };
        ScenarioHost host = await ScenarioHost.StartAsync(options);
        await using (host)
        {
            host.World.SetDefaultModel(model, ScenarioWorld.TenantA);
            ScenarioIdentity member = Grant(host, "member");

            AssertCompleted(await host.StreamAsync(member, "conv-recycle", "CONV-07"), host);

            // 关闭保活：每轮结束即回收 OpenCode 进程；保活：进程留到宿主退出，供追问复用。
            int afterFirst = await host.WaitForOpenCodeProcessesAsync(noKeepAlive ? 0 : 1, TimeSpan.FromSeconds(15));
            Assert.Equal(noKeepAlive ? 0 : 1, afterFirst);
            OpenCodeProcessKeeper keeper = host.Services.GetRequiredService<OpenCodeProcessKeeper>();
            Assert.Equal(0, keeper.ReusedCount);
            // 数量相同也可能是重建的进程，必须由 keeper 确认复用。
            AssertCompleted(await host.StreamAsync(member, "conv-recycle", "CONV-07 again"), host);
            int afterSecond = await host.WaitForOpenCodeProcessesAsync(afterFirst, TimeSpan.FromSeconds(15));
            Assert.Equal(afterFirst, afterSecond);
            Assert.Equal(noKeepAlive ? 0 : 1, keeper.ReusedCount);
        }
    }

    [ScenarioFact]
    [Trait("TestCategory", "session"), Trait("Scenario", "CONV-11")]
    public async Task Scenario_Conversation_DeleteRemovesTheConversationForItsOwnerOnly()
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.Saying("turn-done"));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        ScenarioIdentity member = Grant(host, "member");
        ScenarioIdentity eve = Grant(host, "eve");
        ScenarioIdentity mallory = Grant(host, "mallory", ScenarioIdentity.FullScopes, ScenarioWorld.TenantB);
        AssertCompleted(await host.StreamAsync(member, "conv-delete", "CONV-11"), host);

        using HttpResponseMessage byOtherUser = await host.SendAsync(eve, HttpMethod.Delete, "/api/v1/agent/conversations/conv-delete");
        using HttpResponseMessage byOtherTenant = await host.SendAsync(mallory, HttpMethod.Delete, "/api/v1/agent/conversations/conv-delete");
        using HttpResponseMessage cancelFinished = await host.SendAsync(member, HttpMethod.Post, "/api/v1/agent/conversations/conv-delete/cancel");
        using HttpResponseMessage deleted = await host.SendAsync(member, HttpMethod.Delete, "/api/v1/agent/conversations/conv-delete");
        using HttpResponseMessage gone = await host.SendAsync(member, HttpMethod.Get, "/api/v1/agent/conversations/conv-delete");
        JsonElement list = await host.GetJsonAsync(member, "/api/v1/agent/conversations");

        Assert.Equal(HttpStatusCode.Forbidden, byOtherUser.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, byOtherTenant.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, cancelFinished.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        Assert.Empty(list.EnumerateArray());
        // 软删除：数据保留给审计，但不再对用户可见。
        Assert.True(host.FindRecord(ScenarioWorld.TenantA, "conv-delete")!.IsDeletedByUser);
    }

    [ScenarioFact(requiresPi: true)]
    [Trait("TestCategory", "session"), Trait("Scenario", "CONV-08")]
    public async Task Scenario_Conversation_PiRuntimeRunsPlatformToolsThroughTheBridgeAndKeepsHistory()
    {
        async Task Respond(ModelCall call)
        {
            if (call.LastUserText.Contains("PI-TURN", StringComparison.Ordinal))
            {
                // Pi 把工具按需暴露：先用 tool_search 发现，平台工具以 mcp__openagent__ 前缀出现。
                if (call.ToolResults.Length == 0)
                {
                    await call.CallAsync("tool_search", new { query = "current user profile" });
                    return;
                }
                if (call.ToolResults.Length == 1)
                {
                    await call.CallAsync(call.Tool("get_current_user_profile"), new { });
                    return;
                }
                await call.TextAsync("pi-tool-done");
                return;
            }
            await call.TextAsync("opencode-answer");
        }
        await using ScenarioModel model = await ScenarioModel.StartAsync(Respond);
        ScenarioHost host = await ScenarioHost.StartAsync(new(EnablePi: true));
        await using (host)
        {
            host.World.SetDefaultModel(model, ScenarioWorld.TenantA);
            host.World.SetDefaultModel(model, ScenarioWorld.TenantB);
            ScenarioIdentity alice = Grant(host, "alice");
            ScenarioIdentity bob = Grant(host, "bob", ScenarioIdentity.FullScopes, ScenarioWorld.TenantB);
            string runtimeId = OpenAgent.Contracts.Configuration.RuntimeProfile.PiId;

            SseResult openCode = await host.StreamAsync(alice, "conv-pi", "OPENCODE-TURN first");
            SseResult pi = await host.StreamAsync(alice, "conv-pi", "PI-TURN second", runtimeId: runtimeId);
            SseResult denied = await host.StreamAsync(bob, "conv-pi-denied", "PI-TURN denied", runtimeId: runtimeId);
            SseResult unknown = await host.StreamAsync(alice, "conv-runtime-unknown", "any", runtimeId: "no-such-runtime");

            AssertCompleted(openCode, host);
            AssertCompleted(pi, host);
            Assert.Equal("OpenCode", openCode.Single("runtime").GetProperty("runtime").GetProperty("provider").GetString());
            Assert.Equal("Pi", pi.Single("runtime").GetProperty("runtime").GetProperty("provider").GetString());
            // Pi 的平台工具同样经主站工具桥执行：结果里是本轮已认证的租户。
            Assert.Equal(2, pi.All("tool_result").ToArray().Length);
            Assert.Contains("tenant-a", pi.All("tool_result")[1].GetProperty("content").GetString());
            Assert.Equal("pi-tool-done", pi.Text);
            ConversationRecord record = host.FindRecord(ScenarioWorld.TenantA, "conv-pi")!;
            // Pi 的每次模型步骤各落一条 assistant 消息：两次工具调用步骤正文为空，最后一步是回答。
            string[] replies = ["opencode-answer", "pi-tool-done"];
            ConversationMessage[] assistants = record.Messages.Where(message => message.Role == "assistant").ToArray();
            Assert.Equal(4, assistants.Length);
            Assert.Equal(replies, assistants.Where(message => message.Content.Length > 0).Select(message => message.Content).ToArray());
            // Pi 只对白名单租户启用：其他租户、不存在的运行时 ID 在流开始前就以 ProblemDetails 拒绝，
            // 不创建会话，也不触达任何运行时。
            foreach (SseResult rejected in new[] { denied, unknown })
            {
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
                Assert.Contains("https://error.agent.com/invalid-request", rejected.Body, StringComparison.Ordinal);
                Assert.Contains("The selected runtime is unavailable.", rejected.Body, StringComparison.Ordinal);
                Assert.Empty(rejected.Frames);
            }
            Assert.Null(host.FindRecord(ScenarioWorld.TenantB, "conv-pi-denied"));
            Assert.Null(host.FindRecord(ScenarioWorld.TenantA, "conv-runtime-unknown"));
        }
    }

    [ScenarioFact]
    [Trait("TestCategory", "session"), Trait("Scenario", "CONV-13")]
    public async Task Scenario_Conversation_ReconnectReplaysTheActiveRunWithoutStartingAnother()
    {
        TaskCompletionSource contentSent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Respond(ModelCall call)
        {
            call.Context.Response.ContentType = "text/event-stream";
            await call.Context.Response.StartAsync();
            await call.Context.Response.WriteAsync("data: " + JsonSerializer.Serialize(new
            {
                id = "test", @object = "chat.completion.chunk", created = 1, model = "fixture",
                choices = new[] { new { index = 0, delta = new { role = "assistant", content = "streaming answer" }, finish_reason = (string?)null } }
            }) + "\n\n");
            await call.Context.Response.Body.FlushAsync();
            contentSent.TrySetResult();
            await finish.Task.WaitAsync(TimeSpan.FromSeconds(20), call.Context.RequestAborted);
            // 正文结束后补上收尾块，模型请求才算完整结束。
            await call.Context.Response.WriteAsync("data: " + JsonSerializer.Serialize(new
            {
                id = "test", @object = "chat.completion.chunk", created = 1, model = "fixture",
                choices = new[] { new { index = 0, delta = new { }, finish_reason = "stop" } }
            }) + "\n\ndata: [DONE]\n\n");
            await call.Context.Response.Body.FlushAsync();
        }
        await using ScenarioModel model = await ScenarioModel.StartAsync(Respond);
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        ScenarioIdentity member = Grant(host, "member");
        Task<SseResult> original = host.StreamAsync(member, "conv-reconnect", "CONV-13");
        try
        {
            await contentSent.Task.WaitAsync(TimeSpan.FromSeconds(20));

            // 重连先订阅回放（只读到响应头即返回，流随后结束）；同一会话的并发新请求被拒绝。
            using HttpResponseMessage reconnect = await host.Client.SendAsync(
                host.CreateRequest(member, HttpMethod.Get, "/api/v1/agent/conversations/conv-reconnect/stream"),
                HttpCompletionOption.ResponseHeadersRead);
            using HttpResponseMessage duplicate = await host.Client.SendAsync(host.ChatRequest(member, "conv-reconnect", "duplicate"));
            finish.SetResult();
            string replay = await reconnect.Content.ReadAsStringAsync();
            SseResult finished = await original;

            Assert.Equal(HttpStatusCode.OK, reconnect.StatusCode);
            Assert.Contains("streaming answer", replay, StringComparison.Ordinal);
            Assert.Contains("event: done", replay, StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
            AssertCompleted(finished, host);
            Assert.Equal("streaming answer", finished.Text);
            Assert.Single(model.Requests);
            Assert.Single(host.FindRecord(ScenarioWorld.TenantA, "conv-reconnect")!.Messages, message => message.Role == "assistant");
        }
        finally
        {
            finish.TrySetResult();
        }
    }
}
