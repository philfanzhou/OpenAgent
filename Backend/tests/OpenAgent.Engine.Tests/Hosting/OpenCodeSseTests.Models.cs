using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenAgent.Runtime.OpenCode;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Requests;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>模型场景：默认/指定连接、拒绝、Profile 切换、并发、401/429/500、超时取消、流中断与真实请求工具表。</summary>
public sealed partial class OpenCodeSseTests
{
    [ScenarioFact]
    [Trait("TestCategory", "model"), Trait("Scenario", "MODEL-09")]
    public Task Scenario_Model_ProviderAuthFailureIsClassifiedWithoutLeakingRemoteBodies() =>
        AssertProviderErrorAsync(401, "llmauthfailed", "LlmAuthFailed");

    [ScenarioFact]
    [Trait("TestCategory", "model"), Trait("Scenario", "MODEL-09")]
    public Task Scenario_Model_ProviderRateLimitIsClassifiedWithoutLeakingRemoteBodies() =>
        AssertProviderErrorAsync(429, "llmquotaexceeded", "LlmQuotaExceeded");

    // 未识别形态的 provider 错误沿用通用执行失败码：SSE type 仍带分类，持久化消息只记 Failed 状态（Code 为空）。
    [ScenarioFact]
    [Trait("TestCategory", "model"), Trait("Scenario", "MODEL-09")]
    public Task Scenario_Model_ProviderServerErrorIsClassifiedWithoutLeakingRemoteBodies() =>
        AssertProviderErrorAsync(500, "pipelineexecutionfailed", null);

    private async Task AssertProviderErrorAsync(int status, string type, string? code)
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(call =>
        {
            call.Context.Response.StatusCode = status;
            call.Context.Response.ContentType = "application/json";
            return call.Context.Response.WriteAsync("{\"error\":{\"message\":\"remote-secret-" + status + "-sk-probe\"}}");
        });
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        ScenarioIdentity member = Grant(host, "member");

        SseResult result = await host.StreamAsync(member, "model-status-" + status, "MODEL-09");

        JsonElement error = Assert.Single(result.Frames, frame => frame.Event == "error").Data;
        Assert.EndsWith("/" + type, error.GetProperty("type").GetString(), StringComparison.OrdinalIgnoreCase);
        string traceId = error.GetProperty("traceId").GetString()!;
        Assert.DoesNotContain("remote-secret", result.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-probe", result.Body, StringComparison.Ordinal);
        ConversationRecord record = host.FindRecord(ScenarioWorld.TenantA, "model-status-" + status)!;
        Assert.Equal(ConversationStatus.Failed, record.Status);
        ConversationMessage failure = record.Messages.Last(message => message.Role == "assistant");
        Assert.Equal(code, failure.Metadata?.Error?.Code);
        Assert.Equal("Failed", failure.Metadata?.ExecutionStatus);
        Assert.Equal(traceId, failure.Metadata?.Error?.TraceId);
        Assert.DoesNotContain("remote-secret", JsonSerializer.Serialize(record), StringComparison.Ordinal);
        if (status == 401)
        {
            // 认证失败不重试：一次请求即定性。
            Assert.Single(model.Requests);
        }
        else
        {
            // 限流与 5xx 由运行时按退避重试后才定性：长等待期间 SSE 心跳持续下发，连接不会被闲置断开。
            Assert.True(model.Requests.Count > 1, $"the runtime is expected to retry a {status} provider response");
            Assert.Contains(": heartbeat", result.Body, StringComparison.Ordinal);
        }
    }

    [ScenarioFact]
    [Trait("TestCategory", "model"), Trait("Scenario", "MODEL-12")]
    [Trait("TestCategory", "combined"), Trait("Scenario", "COMBO-15")]
    public async Task Scenario_Model_TurnTimeoutStopsTheRunAndRuntimeRecovers()
    {
        async Task Respond(ModelCall call)
        {
            if (call.Raw.Contains("HANG-MARKER", StringComparison.Ordinal))
            {
                // 模型服务收到请求后永不返回，直到客户端断开。
                call.Context.Response.ContentType = "text/event-stream";
                await call.Context.Response.StartAsync();
                try
                {
                    await Task.Delay(Timeout.Infinite, call.Context.RequestAborted);
                }
                catch (OperationCanceledException)
                {
                }
                return;
            }
            await call.TextAsync("runtime-recovered");
        }
        await using ScenarioModel model = await ScenarioModel.StartAsync(Respond);
        // 分片并行时 OpenCode 冷启动可能明显变慢；把轮次超时放宽到 45 秒，仍远低于默认值 1800 秒，
        // 且先确认请求到达模型再判定超时，避免把冷启动误判为超时路径。
        await using ScenarioHost host = await StartScenarioHostAsync(model, options: new(TurnTimeoutSeconds: 45, NoKeepAlive: true));
        ScenarioIdentity member = Grant(host, "member");

        SseResult timeout = await host.StreamAsync(member, "model-timeout", "HANG-MARKER forever");
        // 先确认故障轮到达模型，排除冷启动本身超时的假通过。
        Assert.Contains(model.Requests, request => request.Body.GetRawText().Contains("HANG-MARKER", StringComparison.Ordinal));

        JsonElement error = Assert.Single(timeout.Frames, frame => frame.Event == "error").Data;
        Assert.EndsWith("/runtimecputimelimitexceeded", error.GetProperty("type").GetString(), StringComparison.OrdinalIgnoreCase);
        ConversationRecord failed = host.FindRecord(ScenarioWorld.TenantA, "model-timeout")!;
        Assert.Equal(ConversationStatus.Failed, failed.Status);
        Assert.Equal("RuntimeCpuTimeLimitExceeded", failed.Messages.Last(message => message.Role == "assistant").Metadata?.Error?.Code);
        // 超时轮次释放了运行时闸门与进程：下一轮照常完成。
        // 仅此测试宿主持有该 options，恢复轮使用正常时限，保留同一运行时与准入闸门。
        host.Services.GetRequiredService<IOptions<OpenCodeOptions>>().Value.TurnTimeoutSeconds = 120;
        SseResult recovered = await host.StreamAsync(member, "model-after-timeout", "MODEL-12");
        AssertCompleted(recovered, host);
        Assert.Equal("runtime-recovered", recovered.Text);
    }

    [ScenarioFact]
    [Trait("TestCategory", "model"), Trait("Scenario", "MODEL-15")]
    public async Task Scenario_Model_RealRequestCarriesSelectedModelKeyAndOnlyAuthorizedTools()
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.Saying("ok"));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        ScenarioIdentity member = Grant(host, "member");

        AssertCompleted(await host.StreamAsync(member, "model-request", "MODEL-15"), host);

        ModelRequest request = Assert.Single(model.Requests);
        JsonElement body = request.Body;
        // OpenCode 对模型请求使用不含 provider 前缀的模型 ID（provider 段为 openagent）。
        Assert.Equal("fixture", body.GetProperty("model").GetString());
        // 到达模型服务的凭据是该连接自己的 API Key，而不是调用方的 Bearer Key。
        Assert.Equal("Bearer key-for-default-model", request.Authorization);
        string[] tools = body.GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("function").GetProperty("name").GetString()!).ToArray();
        // 默认原生策略：没有 bash/write/grep 等原生工具，平台工具经桥以 openagent_ 前缀出现。
        Assert.Contains("openagent_get_current_user_profile", tools);
        Assert.Contains("openagent_update_plan", tools);
        Assert.DoesNotContain(tools, tool => tool is "bash" or "write" or "read" or "grep" or "edit");
        Assert.Contains("MODEL-15", request.Body.GetRawText(), StringComparison.Ordinal);
    }

    [ScenarioFact]
    [Trait("TestCategory", "model"), Trait("Scenario", "MODEL-01")]
    public async Task Scenario_Model_AgentDefaultProfileIsUsedWhenRequestSelectsNothing()
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.Saying("default-answer"));
        await using ScenarioModel other = await ScenarioModel.StartAsync(ScenarioScripts.Saying("other-answer"));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        host.World.Models.Seed(other.Profile(ScenarioWorld.TenantA, "other-model"));
        ScenarioIdentity member = Grant(host, "member");

        SseResult result = await host.StreamAsync(member, "model-default", "MODEL-01");

        AssertCompleted(result, host);
        Assert.Equal("default-answer", result.Text);
        Assert.Single(model.Requests);
        Assert.Empty(other.Requests);
        Assert.Equal("fixture", Assert.Single(model.Requests).Body.GetProperty("model").GetString());
        ConversationMessage assistant = host.FindRecord(ScenarioWorld.TenantA, "model-default")!.Messages
            .Last(message => message.Role == "assistant");
        // 未显式选择时元数据记录空 Profile（表示沿用 Agent 默认），而不是把默认连接写成用户选择。
        Assert.Equal(string.Empty, assistant.Metadata?.LlmProfileId);
        Assert.Equal("default-model", assistant.Metadata?.Extensions?["effectiveLlmProfileId"]);
    }

    [ScenarioFact]
    [Trait("TestCategory", "model"), Trait("Scenario", "MODEL-03")]
    public async Task Scenario_Model_SelectedProfileOverridesAgentDefault()
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.Saying("default-answer"));
        await using ScenarioModel selected = await ScenarioModel.StartAsync(ScenarioScripts.Saying("selected-answer"));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        host.World.Models.Seed(selected.Profile(ScenarioWorld.TenantA, "profile-b", "fixture-b"));
        ScenarioIdentity member = Grant(host, "member");

        SseResult result = await host.StreamAsync(member, "model-selected", "MODEL-03", llmProfileId: "profile-b");

        AssertCompleted(result, host);
        Assert.Equal("selected-answer", result.Text);
        Assert.Empty(model.Requests);
        ModelRequest request = Assert.Single(selected.Requests);
        Assert.Equal("fixture-b", request.Body.GetProperty("model").GetString());
        Assert.Equal("Bearer key-for-profile-b", request.Authorization);
        Assert.Equal("profile-b", host.FindRecord(ScenarioWorld.TenantA, "model-selected")!.Messages
            .Last(message => message.Role == "assistant").Metadata?.LlmProfileId);
    }

    [ScenarioFact]
    [Trait("TestCategory", "model"), Trait("Scenario", "MODEL-07")]
    public async Task Scenario_Model_SwitchingProfileMidConversationKeepsHistory()
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.Saying("answer-from-default"));
        await using ScenarioModel selected = await ScenarioModel.StartAsync(ScenarioScripts.Saying("answer-from-b"));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        host.World.Models.Seed(selected.Profile(ScenarioWorld.TenantA, "profile-b", "fixture-b"));
        ScenarioIdentity member = Grant(host, "member");

        AssertCompleted(await host.StreamAsync(member, "model-switch", "SWITCH-FIRST question"), host);
        AssertCompleted(await host.StreamAsync(member, "model-switch", "SWITCH-SECOND question", llmProfileId: "profile-b"), host);

        Assert.Equal(2, model.Requests.Count + selected.Requests.Count);
        Assert.Single(model.Requests);
        string second = Assert.Single(selected.Requests).Body.GetRawText();
        Assert.Contains("answer-from-default", second, StringComparison.Ordinal);
        Assert.Contains("SWITCH-FIRST question", second, StringComparison.Ordinal);
        ConversationRecord record = host.FindRecord(ScenarioWorld.TenantA, "model-switch")!;
        Assert.Equal("answer-from-default", record.Messages.Where(message => message.Role == "assistant").Select(message => message.Content).First());
    }

    [ScenarioTheory]
    [Trait("TestCategory", "model"), Trait("Scenario", "MODEL-04")]
    [InlineData("missing-profile")]
    [InlineData("foreign-profile")]
    public async Task Scenario_Model_UnknownOrForeignProfileFailsBeforeAnyModelCall(string profileId)
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.Saying("must not run"));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        host.World.Models.Seed(model.Profile(ScenarioWorld.TenantB, "foreign-profile"));
        ScenarioIdentity member = Grant(host, "member");

        SseResult result = await host.StreamAsync(member, "model-unknown", "MODEL-04", llmProfileId: profileId);

        // 模型连接在流开始前解析失败：以 ProblemDetails 拒绝，不创建会话，也不触达任何模型。
        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
        using JsonDocument problem = JsonDocument.Parse(result.Body);
        Assert.Equal((int)AgentErrorCode.LlmModelNotFound, problem.RootElement.GetProperty("errorCode").GetInt32());
        Assert.Equal("https://error.agent.com/llm-model-not-found", problem.RootElement.GetProperty("type").GetString());
        Assert.DoesNotContain(profileId, result.Body, StringComparison.Ordinal);
        Assert.Empty(result.Frames);
        Assert.Empty(model.Requests);
        Assert.Equal(0, host.Store.Count);
    }

    [ScenarioTheory]
    [Trait("TestCategory", "model"), Trait("Scenario", "MODEL-02")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Scenario_Model_FallsBackToInlineModelOrReportsMissingDefault(bool inlineConfigured)
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.Saying("inline-answer"));
        await using ScenarioHost host = await ScenarioHost.StartAsync();
        host.World.Models.Seed(model.Profile(ScenarioWorld.TenantA, "default-model"));
        host.World.SeedAgent(ScenarioWorld.TenantA, "default", config =>
        {
            config.OpenCode.DefaultLlmProfileId = "deleted-profile";
            if (inlineConfigured)
            {
                config.OpenCode.Model = new OpenCodeModelConfig
                {
                    ModelId = "fixture", Endpoint = model.Endpoint, ApiKey = "inline-key", ContextTokens = 64_000
                };
            }
        });
        ScenarioIdentity member = Grant(host, "member");

        SseResult result = await host.StreamAsync(member, "model-fallback", "MODEL-05");

        if (inlineConfigured)
        {
            // 默认连接已删除：回落到 Agent 内嵌模型，而不是让 Agent 不可用。
            AssertCompleted(result, host);
            Assert.Equal("inline-answer", result.Text);
            Assert.Equal("Bearer inline-key", Assert.Single(model.Requests).Authorization);
        }
        else
        {
            Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
            Assert.Contains("missingrequiredfield", result.Body, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(result.Frames);
            Assert.Empty(model.Requests);
            Assert.Equal(0, host.Store.Count);
        }
    }

    [ScenarioFact]
    [Trait("TestCategory", "model"), Trait("Scenario", "MODEL-08")]
    public async Task Scenario_Model_WithoutModelInvokeScope_IsDeniedBeforeContactingProvider()
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.Saying("must not run"));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        ScenarioIdentity chatter = Grant(host, "chatter", "agent.execute");

        SseResult result = await host.StreamAsync(chatter, "model-denied", "MODEL-08");

        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        AssertNoRuntimeSideEffects(host, model, "model-denied");
    }

    private static async Task WriteContentAsync(ModelCall call, string content)
    {
        call.Context.Response.ContentType = "text/event-stream";
        await call.Context.Response.StartAsync();
        await call.Context.Response.WriteAsync("data: " + JsonSerializer.Serialize(new
        {
            id = "test", @object = "chat.completion.chunk", created = 1, model = "fixture",
            choices = new[] { new { index = 0, delta = new { role = "assistant", content }, finish_reason = (string?)null } }
        }) + "\n\n");
        await call.Context.Response.Body.FlushAsync();
    }

    private static async Task HangAfterContentAsync(ModelCall call, string content)
    {
        await WriteContentAsync(call, content);
        try
        {
            await Task.Delay(Timeout.Infinite, call.Context.RequestAborted);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [ScenarioFact]
    [Trait("TestCategory", "model"), Trait("Scenario", "MODEL-13")]
    public async Task Scenario_Model_UserCancelStopsTheRunAndPersistsCancelledState()
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(call => HangAfterContentAsync(call, "partial answer"));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        ScenarioIdentity member = Grant(host, "member");
        using HttpRequestMessage request = host.ChatRequest(member, "model-cancel", "MODEL-13");
        using HttpResponseMessage response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        List<string> lines = [];
        using StreamReader reader = new(await response.Content.ReadAsStreamAsync());
        string? line;
        while ((line = await reader.ReadLineAsync()) is not null && !line.Contains("partial answer", StringComparison.Ordinal))
        {
            lines.Add(line);
        }

        using HttpResponseMessage cancel = await host.SendAsync(member, HttpMethod.Post, "/api/v1/agent/conversations/model-cancel/cancel");
        string rest = await reader.ReadToEndAsync();

        Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);
        string body = string.Join("\n", lines) + "\n" + rest;
        Assert.DoesNotContain("event: error", body, StringComparison.Ordinal);
        Assert.Contains("event: done", rest);
        Assert.Contains("\"status\":\"Cancelled\"", rest, StringComparison.Ordinal);
        ConversationRecord record = host.FindRecord(ScenarioWorld.TenantA, "model-cancel")!;
        Assert.Equal(ConversationStatus.Cancelled, record.Status);
        Assert.Contains("partial answer", string.Concat(record.Messages.Where(message => message.Role == "assistant")
            .Select(message => message.Content)), StringComparison.Ordinal);
    }

    /// <summary>模型服务在正文开始后直接断开连接（不结束 SSE 流、不返回 [DONE]）。</summary>
    private static async Task BreakMidFrameAsync(ModelCall call, string content)
    {
        call.Context.Response.ContentType = "text/event-stream";
        await call.Context.Response.WriteAsync("data: " + JsonSerializer.Serialize(new
        {
            id = "test", @object = "chat.completion.chunk", created = 1, model = "fixture",
            choices = new[] { new { index = 0, delta = new { role = "assistant", content }, finish_reason = (string?)null } }
        })); // 尚未发送 SSE 帧分隔符，在事件完成前断开。
        await call.Context.Response.Body.FlushAsync();
        call.Context.Abort();
    }

    [ScenarioFact]
    [Trait("TestCategory", "model"), Trait("Scenario", "MODEL-14")]
    public async Task Scenario_Model_BrokenProviderStreamNeverPersistsPartialOutputAsAFinalAnswer()
    {
        int attempts = 0;
        await using ScenarioModel model = await ScenarioModel.StartAsync(call =>
            Interlocked.Increment(ref attempts) == 1
                ? BreakMidFrameAsync(call, "ABANDONED-PARTIAL")
                : call.TextAsync("recovered-answer"));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        ScenarioIdentity member = Grant(host, "member");
        SseResult result = await host.StreamAsync(member, "model-broken-stream", "MODEL-14");
        AssertCompleted(result, host);
        Assert.Equal(2, attempts);
        Assert.Equal("recovered-answer", result.Text);
        ConversationRecord record = host.FindRecord(ScenarioWorld.TenantA, "model-broken-stream")!;
        Assert.Equal(ConversationStatus.Completed, record.Status);
        ConversationMessage assistant = Assert.Single(record.Messages, message => message.Role == "assistant");
        Assert.Equal("recovered-answer", assistant.Content);
    }

    [ScenarioFact]
    [Trait("TestCategory", "model"), Trait("Scenario", "MODEL-18")]
    public async Task Scenario_Model_DisconnectAfterDeliveredContent()
    {
        TaskCompletionSource delivered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        await using ScenarioModel model = await ScenarioModel.StartAsync(async call =>
        {
            if (Interlocked.Increment(ref attempts) > 1)
            {
                await call.TextAsync("second-answer");
                return;
            }

            await WriteContentAsync(call, "first-part");
            await delivered.Task.WaitAsync(TimeSpan.FromSeconds(20), call.Context.RequestAborted);
            call.Context.Abort();
        });
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        ScenarioIdentity member = Grant(host, "member");
        using HttpRequestMessage request = host.ChatRequest(member, "model-delivered", "MODEL-18");
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(45));
        using HttpResponseMessage response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using StreamReader reader = new(await response.Content.ReadAsStreamAsync(timeout.Token));
        string? line;
        while ((line = await reader.ReadLineAsync(timeout.Token)) is not null)
        {
            if (line.StartsWith("data:", StringComparison.Ordinal) && line.Contains("first-part", StringComparison.Ordinal))
            {
                delivered.SetResult();
                break;
            }
        }
        Assert.True(delivered.Task.IsCompletedSuccessfully);
        string tail = await reader.ReadToEndAsync(timeout.Token);
        Assert.Contains("event: done", tail);
        Assert.Contains("event: error", tail);
        Assert.Contains("llmconnectionfailed", tail, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("second-answer", tail);
        ConversationRecord record = host.FindRecord(ScenarioWorld.TenantA, "model-delivered")!;
        Assert.Equal(ConversationStatus.Failed, record.Status);
        ConversationMessage partial = Assert.Single(record.Messages, message => message.Role == "assistant");
        Assert.Equal("first-part", partial.Content);
        Assert.Equal("LlmConnectionFailed", partial.Metadata?.Error?.Code);

        SseResult resumed = await host.StreamAsync(member, "model-delivered", "try again");
        AssertCompleted(resumed, host);
        Assert.Equal("second-answer", resumed.Text);
        Assert.Equal(2, attempts);
    }

    [ScenarioFact]
    [Trait("TestCategory", "model"), Trait("Scenario", "MODEL-16")]
    public async Task Scenario_Model_ConcurrentConversationsRunIndependentlyAndSameConversationIsExclusive()
    {
        TaskCompletionSource bothStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int arrivals = 0;
        TaskCompletionSource hangingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Respond(ModelCall call)
        {
            string marker = call.LastUserText.Contains("CONVO-B", StringComparison.Ordinal) ? "CONVO-B" : "CONVO-A";
            if (call.LastUserText.Contains("HANG", StringComparison.Ordinal))
            {
                hangingStarted.SetResult();
                await HangAfterContentAsync(call, "hanging");
                return;
            }
            if (Interlocked.Increment(ref arrivals) == 2) bothStarted.SetResult();
            await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(20), call.Context.RequestAborted);
            await call.TextAsync("reply-for-" + marker);
        }
        await using ScenarioModel model = await ScenarioModel.StartAsync(Respond);
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        ScenarioIdentity member = Grant(host, "member");

        Task<SseResult> first = host.StreamAsync(member, "model-concurrent-a", "CONVO-A hello");
        Task<SseResult> second = host.StreamAsync(member, "model-concurrent-b", "CONVO-B hello");
        SseResult[] both = await Task.WhenAll(first, second);

        Assert.All(both, result => AssertCompleted(result, host));
        Assert.Equal("reply-for-CONVO-A", both[0].Text);
        Assert.Equal("reply-for-CONVO-B", both[1].Text);
        Assert.Equal("reply-for-CONVO-A", host.FindRecord(ScenarioWorld.TenantA, "model-concurrent-a")!.Messages
            .Last(message => message.Role == "assistant").Content);
        Assert.Equal("reply-for-CONVO-B", host.FindRecord(ScenarioWorld.TenantA, "model-concurrent-b")!.Messages
            .Last(message => message.Role == "assistant").Content);

        // 同一会话同时只允许一个在跑的轮次：第二个请求被拒绝，且不触达模型。
        using HttpRequestMessage hang = host.ChatRequest(member, "model-exclusive", "HANG here");
        using HttpResponseMessage hanging = await host.Client.SendAsync(hang, HttpCompletionOption.ResponseHeadersRead);
        await hangingStarted.Task.WaitAsync(TimeSpan.FromSeconds(20));
        using HttpResponseMessage duplicate = await host.Client.SendAsync(host.ChatRequest(member, "model-exclusive", "second"));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        using HttpResponseMessage cancel = await host.SendAsync(member, HttpMethod.Post, "/api/v1/agent/conversations/model-exclusive/cancel");
        Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);
        await hanging.Content.ReadAsStringAsync();
        Assert.Equal(3, model.Requests.Count);
    }

    [ScenarioFact]
    [Trait("TestCategory", "model"), Trait("Scenario", "MODEL-17")]
    public async Task Scenario_Model_CatalogListsOnlyOwnTenantProfilesAuthorizedForTheCaller()
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.Saying("unused"));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        host.World.Models.Seed(model.Profile(ScenarioWorld.TenantA, "profile-b", "fixture-b"));
        host.World.Models.Seed(model.Profile(ScenarioWorld.TenantB, "tenant-b-model"));
        ScenarioIdentity member = Grant(host, "member");
        ScenarioIdentity chatter = Grant(host, "chatter", "agent.execute");
        ScenarioIdentity outsider = Grant(host, "outsider", ScenarioIdentity.FullScopes, ScenarioWorld.TenantB);

        string own = await body(member);
        string denied = await body(chatter);
        string foreign = await body(outsider);

        string[] expected = ["default-model", "profile-b"];
        Assert.Equal(expected, JsonSerializer.Deserialize<JsonElement>(own)
            .GetProperty("models").EnumerateArray().Select(item => item.GetProperty("id").GetString()).Order(StringComparer.Ordinal).ToArray());
        Assert.DoesNotContain("key-for", own, StringComparison.Ordinal);
        Assert.Equal("""{"models":[]}""", denied);
        string[] foreignModels = ["tenant-b-model"];
        Assert.Equal(foreignModels, JsonSerializer.Deserialize<JsonElement>(foreign)
            .GetProperty("models").EnumerateArray().Select(item => item.GetProperty("id").GetString()).ToArray());

        async Task<string> body(ScenarioIdentity who)
        {
            using HttpResponseMessage response = await host.SendAsync(who, HttpMethod.Get, "/api/v1/agent/models");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadAsStringAsync();
        }
    }
}
