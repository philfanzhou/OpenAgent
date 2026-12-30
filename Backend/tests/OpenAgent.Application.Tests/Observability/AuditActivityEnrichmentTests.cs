using System.Diagnostics;
using System.Text.Json;
using System.Collections.Concurrent;
using OpenAgent.Application.Execution;
using OpenAgent.Application.Observability;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;
using Xunit;

namespace OpenAgent.Application.Tests.Observability;

/// <summary>
/// 审计 Activity 的标签契约：身份 + 登录名 + 对话内容必须全部落在同一个
/// Activity 上——审计网关按这些属性名掩码内容、提升 agent、定位用户。
/// </summary>
public class AuditActivityEnrichmentTests
{
    [Fact]
    public void Publish_WithUsernameAndContent_AllTagsLandOnOneActivity()
    {
        List<Activity> stopped = [];
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == "OpenAgent.Engine",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = stopped.Add,
        };
        ActivitySource.AddActivityListener(listener);

        using ActivitySource source = new("OpenAgent.Engine");
        using Activity? activity = source.StartActivity("POST /api/v1/agent/chat/stream");
        Assert.NotNull(activity);

        TurnContext turn = new()
        {
            TenantId = "tenant-1",
            UserId = "8b95d904-12fb-42cc-b31e-88ef997329a7",
            ConversationId = "conv-001",
            TraceId = "trace-001",
            AgentId = "cs-bot",
            ConversationType = ConversationType.User
        };

        Assert.True(AuditActivityEnrichment.Publish(turn, "sinzoli"));
        AuditActivityEnrichment.PublishContent("我买的手机三天没发货", "您的订单已发货");

        Assert.Equal("sinzoli", activity.GetTagItem("openagent.username"));
        Assert.Equal("conv-001", activity.GetTagItem("openagent.conversation_id"));
        Assert.Equal("cs-bot", activity.GetTagItem("openagent.agent_id"));
        Assert.Equal("我买的手机三天没发货", activity.GetTagItem("langfuse.observation.input"));
        Assert.Equal("您的订单已发货", activity.GetTagItem("langfuse.observation.output"));
    }

    [Fact]
    public void Publish_WithoutCurrentActivity_StillCarriesIdentityAndContentOnAnExportedSpan()
    {
        // 回归（线上实证）：HTTP 请求 span 缺失时 Activity.Current 为 null。旧实现在这种
        // 情况下静默丢弃整轮对话——审计台只剩工具 span，用户提问与模型回答永远到不了
        // 审计链路，引擎日志反复出现
        // "OTLP trace export is configured but the conversation turn audit identity could not be attached to a span."。
        // 审计内容必须不依赖"碰巧有当前 Activity"：没有时就自建回合 span 承载。
        ConcurrentQueue<Activity> stopped = new();
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == "OpenAgent.Engine",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = span =>
            {
                if (Equals(span.GetTagItem(AuditAttributeNames.TraceId), "trace-no-current")) stopped.Enqueue(span);
            },
        };
        ActivitySource.AddActivityListener(listener);
        Activity? previous = Activity.Current;
        Activity.Current = null;
        try
        {
            using (AuditActivityEnrichment.BeginTurn())
            {
                TurnContext turn = new()
                {
                    TenantId = "tenant-1",
                    UserId = "u-1",
                    ConversationId = "conv-no-current",
                    TraceId = "trace-no-current",
                    AgentId = "cs-bot",
                    ConversationType = ConversationType.User
                };

                Assert.True(AuditActivityEnrichment.Publish(turn, "sinzoli"));
                AuditActivityEnrichment.PublishContent("FA近半年有哪些产品出现过 EOS 失效？", "MPQ70244FSGRHE 等 3 个");
            }
        }
        finally
        {
            Activity.Current = previous;
        }

        Activity span = Assert.Single(stopped);
        Assert.Equal("conv-no-current", span.GetTagItem(AuditAttributeNames.ConversationId));
        Assert.Equal("u-1", span.GetTagItem(AuditAttributeNames.UserId));
        Assert.Equal("cs-bot", span.GetTagItem(AuditAttributeNames.AgentId));
        Assert.Equal("sinzoli", span.GetTagItem("openagent.username"));
        Assert.Equal("FA近半年有哪些产品出现过 EOS 失效？", span.GetTagItem("langfuse.observation.input"));
        Assert.Equal("MPQ70244FSGRHE 等 3 个", span.GetTagItem("langfuse.observation.output"));
    }

    [Fact]
    public void BeginTurn_UnderAPropagatedUpstreamSpan_OwnsATurnSpanParentedOntoIt()
    {
        // 回归（线上实证）：同步 /chat 路径里 Activity.Current 是 Router 经 traceparent 传入、
        // 由 ASP.NET 在本进程重建的 HTTP span。它只是副本：写在它上面的标签不随本进程导出，
        // 于是 Engine 的工具/模型子 span 全都没有会话身份，审计台按会话只看得到 Router 那一个
        // span——"有原文、没过程"。BeginTurn 必须在它之下新建本进程拥有的回合 span，并挂到
        // 同一条 trace 上，这样身份、内容和子 span 都能到达审计链路。
        ConcurrentQueue<Activity> stopped = new();
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == "OpenAgent.Engine",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = stopped.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);

        // Stand-in for the framework-rebuilt upstream HTTP span: a *different* source, W3C ids.
        using ActivitySource upstreamSource = new("Microsoft.AspNetCore.Hosting");
        using ActivityListener upstreamListener = new()
        {
            ShouldListenTo = source => ReferenceEquals(source, upstreamSource),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(upstreamListener);
        Activity? previous = Activity.Current;
        Activity upstream = upstreamSource.StartActivity("POST /api/v1/agent/chat", ActivityKind.Server)!;
        Activity.Current = upstream;
        try
        {
            using Activity? turn = AuditActivityEnrichment.BeginTurn();
            Assert.NotNull(turn);
            Assert.Equal("OpenAgent.ConversationTurn", turn.OperationName);
            // Same trace as the upstream span, and parented onto it.
            Assert.Equal(upstream.TraceId, turn.TraceId);
            Assert.Equal(upstream.SpanId, turn.ParentSpanId);
            Assert.NotEqual(upstream.SpanId, turn.SpanId);
            // It is this process's own span, so what we publish lands on an exported activity.
            Assert.True(ReferenceEquals(Activity.Current, turn));
        }
        finally
        {
            Activity.Current = previous;
        }
    }

    [Fact]
    public void BeginTurn_InsideThisProcesssOwnSpan_ReusesItAndCreatesNothing()
    {
        // 流式路径：ConversationRun 已经用本进程的 source 建好了 OpenAgent.ConversationRun，
        // 工具 span 已正确挂在它下面。BeginTurn 不得再插一层，否则 bridge.ParentId == producer.SpanId
        // 的契约（TurnAuditExportTests）会被打破。
        int created = 0;
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == "OpenAgent.Engine",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStarted = _ => created++,
        };
        ActivitySource.AddActivityListener(listener);
        using ActivitySource own = new("OpenAgent.Engine");
        Activity? previous = Activity.Current;
        using Activity producer = own.StartActivity("OpenAgent.ConversationRun", ActivityKind.Internal)!;
        Activity.Current = producer;
        int before = created;
        try
        {
            using Activity? turn = AuditActivityEnrichment.BeginTurn();
            Assert.Null(turn);
            Assert.Equal(before, created);
        }
        finally
        {
            Activity.Current = previous;
        }
    }

    [Fact]
    public void Publish_WithoutListenerAndWithoutCurrentActivity_ReturnsFalseAndDropsNothingLoudly()
    {
        // 完全未开启追踪的部署：没有监听器，自建 span 也会是 null。此时返回 false
        // 让调用方照旧上报"缺失身份"告警，并且不得抛出异常拖垮聊天。
        TurnContext turn = new()
        {
            TenantId = "tenant-1",
            UserId = "u-1",
            TraceId = "t-1",
            AgentId = "cs-bot",
            ConversationType = ConversationType.User
        };
        Assert.False(AuditActivityEnrichment.Publish(turn, "sinzoli"));
        AuditActivityEnrichment.PublishContent("q", "a");
        Assert.Null(Activity.Current);
    }

    [Fact]
    public void Publish_WithBareActivity_ReturnsFalse()
    {
        using Activity activity = new Activity("bare").Start();
        TurnContext turn = new()
        {
            TenantId = "tenant-1", UserId = "user-1", ConversationId = "conv-1", TraceId = "trace-1"
        };

        Assert.False(AuditActivityEnrichment.Publish(turn));
        Assert.Null(activity.GetTagItem(AuditAttributeNames.ConversationId));
    }

    [Fact]
    public void StartToolCall_EndToolCall_EmitToolObservationSpan()
    {
        ConcurrentQueue<Activity> stopped = new();
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == "OpenAgent.Engine",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = span =>
            {
                if (Equals(span.GetTagItem(AuditAttributeNames.TraceId), "trace-tool")) stopped.Enqueue(span);
            },
        };
        ActivitySource.AddActivityListener(listener);

        using ActivitySource source = new("OpenAgent.Engine");
        using Activity? turn = source.StartActivity("POST /api/v1/agent/chat/stream");
        Assert.NotNull(turn);

        TurnContext turnContext = new()
        {
            TenantId = "tenant-1",
            UserId = "8b95d904-12fb",
            ConversationId = "conv-tool",
            TraceId = "trace-tool",
            AgentId = "cs-bot",
            ConversationType = ConversationType.User
        };
        var call = new AgentStreamEvent { Type = AgentStreamEventType.ToolCall, ToolName = "filesystem.read", ToolCallId = "call-1", ToolArguments = new { path = "/data/orders.xlsx" } };
        using ToolAuditTrail audit = new(turnContext, "sinli");
        audit.Observe(call);
        Assert.Same(turn, Activity.Current);

        audit.Observe(new AgentStreamEvent { Type = AgentStreamEventType.ToolResult, ToolName = "filesystem.read", ToolCallId = "call-1", Content = "订单数据 3 条" });
        Activity toolSpan = Assert.Single(stopped);

        Assert.Equal("filesystem.read", toolSpan.OperationName);
        Assert.Equal("sinli", toolSpan.GetTagItem("openagent.username"));
        Assert.Equal("cs-bot", toolSpan.GetTagItem("openagent.agent_id"));
        Assert.Equal("tool", toolSpan.GetTagItem("langfuse.observation.type"));
        Assert.Contains("orders.xlsx", toolSpan.GetTagItem("langfuse.observation.input") as string);
        Assert.Contains("订单数据 3 条", toolSpan.GetTagItem("langfuse.observation.output") as string);
        Assert.Equal("completed", toolSpan.GetTagItem("openagent.tool.status"));
    }

    [Fact]
    public void ToolAuditTrail_ReusesTurnAttributesAcrossToolSpans()
    {
        ConcurrentQueue<Activity> stopped = new();
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == "OpenAgent.Engine",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = span =>
            {
                if (Equals(span.GetTagItem(AuditAttributeNames.TraceId), "trace-tool-reuse")) stopped.Enqueue(span);
            },
        };
        ActivitySource.AddActivityListener(listener);

        TurnContext turn = new()
        {
            TenantId = "tenant-reuse",
            UserId = "user-reuse",
            ConversationId = "conv-reuse",
            TraceId = "trace-tool-reuse",
            AgentId = "agent-reuse",
            ConversationType = ConversationType.User
        };
        using ToolAuditTrail audit = new(turn, "user-name");
        audit.Observe(new AgentStreamEvent { Type = AgentStreamEventType.ToolCall, ToolCallId = "reuse-1", ToolName = "first" });
        audit.Observe(new AgentStreamEvent { Type = AgentStreamEventType.ToolResult, ToolCallId = "reuse-1", Content = "ok" });
        audit.Observe(new AgentStreamEvent { Type = AgentStreamEventType.ToolCall, ToolCallId = "reuse-2", ToolName = "second" });
        audit.Observe(new AgentStreamEvent { Type = AgentStreamEventType.ToolResult, ToolCallId = "reuse-2", Content = "ok", ToolFailed = true });

        Activity[] spans = stopped.ToArray();
        Assert.Equal(2, spans.Length);
        foreach (Activity span in spans)
        {
            Assert.Equal("tenant-reuse", span.GetTagItem(AuditAttributeNames.TenantId));
            Assert.Equal("user-reuse", span.GetTagItem(AuditAttributeNames.UserId));
            Assert.Equal("conv-reuse", span.GetTagItem(AuditAttributeNames.ConversationId));
            Assert.Equal("agent-reuse", span.GetTagItem(AuditAttributeNames.AgentId));
            Assert.Equal("trace-tool-reuse", span.GetTagItem(AuditAttributeNames.TraceId));
            Assert.Equal("user-name", span.GetTagItem("openagent.username"));
        }
        Assert.Equal(["completed", "failed"], spans.Select(span => span.GetTagItem("openagent.tool.status")));
    }

    [Fact]
    public void ToolCallArguments_LongerThanLimit_AreTruncated()
    {
        ConcurrentQueue<Activity> stopped = new();
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == "OpenAgent.Engine",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = span =>
            {
                if (Equals(span.GetTagItem(AuditAttributeNames.TraceId), "trace-tool-truncation")) stopped.Enqueue(span);
            },
        };
        ActivitySource.AddActivityListener(listener);

        TurnContext turnContext = new()
        {
            TenantId = "tenant-1",
            UserId = "u",
            TraceId = "trace-tool-truncation",
            ConversationType = ConversationType.User
        };
        var call = new AgentStreamEvent { Type = AgentStreamEventType.ToolCall, ToolCallId = "big-1", ToolName = "big", ToolArguments = new string('x', 9000) };
        using (ToolAuditTrail audit = new(turnContext, null))
        {
            audit.Observe(call);
        }

        var input = Assert.Single(stopped).GetTagItem("langfuse.observation.input") as string;
        Assert.NotNull(input);
        Assert.True(input.Length < 9000);
        Assert.Contains("审计截断", input);
    }

    [Fact]
    public void ToolCallArguments_ThatAreObjects_AreSerializedAsJson_NotDotNetTypeNames()
    {
        // 回归：运行时以 object 传参，字典直接 ToString() 只会导出
        // "System.Collections.Generic.Dictionary`2[System.String,System.Object]"，
        // 审计台因此无法看到工具实际收到了什么参数。
        ConcurrentQueue<Activity> stopped = new();
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == "OpenAgent.Engine",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = span =>
            {
                if (Equals(span.GetTagItem(AuditAttributeNames.TraceId), "trace-tool-object-args")) stopped.Enqueue(span);
            },
        };
        ActivitySource.AddActivityListener(listener);

        TurnContext turnContext = new()
        {
            TenantId = "tenant-1",
            UserId = "u",
            TraceId = "trace-tool-object-args",
            ConversationType = ConversationType.User
        };
        Dictionary<string, object?> arguments = new()
        {
            ["query"] = "FA近半年 EOS 失效",
            ["limit"] = 5,
            ["includeArchived"] = false,
        };
        var call = new AgentStreamEvent
        {
            Type = AgentStreamEventType.ToolCall, ToolCallId = "obj-1", ToolName = "search", ToolArguments = arguments
        };
        using (ToolAuditTrail audit = new(turnContext, null))
        {
            audit.Observe(call);
        }

        string? input = Assert.Single(stopped).GetTagItem("langfuse.observation.input") as string;
        Assert.NotNull(input);
        Assert.DoesNotContain("System.Collections.Generic", input);
        using JsonDocument parsed = JsonDocument.Parse(input);
        Assert.Equal("FA近半年 EOS 失效", parsed.RootElement.GetProperty("query").GetString());
        Assert.Equal(5, parsed.RootElement.GetProperty("limit").GetInt32());
        Assert.False(parsed.RootElement.GetProperty("includeArchived").GetBoolean());
    }

    [Fact]
    public void ToolCallArguments_ThatArePlainStrings_ArePassedThroughUnchanged()
    {
        // 字串参数本就是可读文本，不应被二次加引号包成 JSON 字符串字面量。
        ConcurrentQueue<Activity> stopped = new();
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == "OpenAgent.Engine",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = span =>
            {
                if (Equals(span.GetTagItem(AuditAttributeNames.TraceId), "trace-tool-string-args")) stopped.Enqueue(span);
            },
        };
        ActivitySource.AddActivityListener(listener);

        TurnContext turnContext = new()
        {
            TenantId = "tenant-1",
            UserId = "u",
            TraceId = "trace-tool-string-args",
            ConversationType = ConversationType.User
        };
        var call = new AgentStreamEvent
        {
            Type = AgentStreamEventType.ToolCall, ToolCallId = "str-1", ToolName = "echo", ToolArguments = "raw text"
        };
        using (ToolAuditTrail audit = new(turnContext, null))
        {
            audit.Observe(call);
        }

        Assert.Equal("raw text", Assert.Single(stopped).GetTagItem("langfuse.observation.input") as string);
    }

    [Fact]
    public void Tools_IsolateSameIdBetweenTurnsAndIgnoreOrphansAndBridgeCalls()
    {
        ConcurrentQueue<Activity> stopped = new();
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == "OpenAgent.Engine",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = span =>
            {
                if (Equals(span.GetTagItem(AuditAttributeNames.TraceId), "trace-tool-isolation")) stopped.Enqueue(span);
            }
        };
        ActivitySource.AddActivityListener(listener);
        TurnContext turn = new() { ConversationId = "first", TenantId = "tenant", UserId = "user", TraceId = "trace-tool-isolation" };
        using ToolAuditTrail first = new(turn, null);
        using ToolAuditTrail second = new(turn with { ConversationId = "second" }, null);
        AgentStreamEvent start = new() { Type = AgentStreamEventType.ToolCall, ToolName = "native_tool", ToolCallId = "shared" };
        AgentStreamEvent result = start with { Type = AgentStreamEventType.ToolResult };
        first.Observe(result with { ToolCallId = "orphan" });
        first.Observe(start with { ToolCallId = "update-only", IsToolUpdate = true });
        first.Observe(start with { ToolCallId = "bridge", IsBridgedTool = true });
        first.Observe(start);
        second.Observe(start);
        first.Dispose();
        second.Observe(start with { ToolName = "external_tool", IsToolUpdate = true });
        second.Observe(result with { ToolFailed = true });

        Assert.Collection(stopped,
            span =>
            {
                Assert.Equal("first", span.GetTagItem(AuditAttributeNames.ConversationId));
                Assert.Equal("aborted", span.GetTagItem("openagent.tool.status"));
            },
            span =>
            {
                Assert.Equal("second", span.GetTagItem(AuditAttributeNames.ConversationId));
                Assert.Equal("external_tool", span.DisplayName);
                Assert.Equal("failed", span.GetTagItem("openagent.tool.status"));
            });
    }
}
