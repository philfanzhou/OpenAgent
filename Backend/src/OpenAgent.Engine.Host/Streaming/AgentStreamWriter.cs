using System.Text.Json;
using OpenAgent.Contracts.Requests;

namespace OpenAgent.Engine.Host.Streaming;

internal static class AgentStreamWriter
{
    private static readonly TimeSpan StreamHeartbeatInterval = TimeSpan.FromSeconds(15);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static async Task WriteSseStreamAsync(
        HttpContext context,
        ConversationRun run,
        string traceId,
        string conversationId,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        // Register before writing the first frame, which can fail if the client has disconnected.
        using ConversationRun.Subscription subscription = run.Subscribe();
        await WriteSseStreamAsync(
            context, subscription.ReadAsync(cancellationToken), traceId, conversationId, logger,
            cancellationToken, () => run.CompletionStatus, run.Request.TurnId.ToString("N")).ConfigureAwait(false);
    }

    internal static async Task WriteSseStreamAsync(
        HttpContext context,
        IAsyncEnumerable<AgentStreamEvent> events,
        string traceId,
        string conversationId,
        ILogger logger,
        CancellationToken cancellationToken,
        Func<string?>? completionStatus = null,
        string? turnId = null)
    {
        // Resolve authorization/admission before committing SSE headers. Queue-full failures
        // remain HTTP problems; accepted waiters immediately yield a queued status event.
        await using IAsyncEnumerator<AgentStreamEvent> enumerator = events.GetAsyncEnumerator(cancellationToken);
        bool available = await enumerator.MoveNextAsync().ConfigureAwait(false);
        context.Response.StatusCode = StatusCodes.Status200OK;
        StreamingResponseHeaders.ApplySse(context);
        TokenUsage? usage = null;
        ContextWindowSnapshot? contextWindow = null;
        string? modelId = null;
        string? turnTraceId = null;
        await using StreamingHeartbeat heartbeat = StreamingHeartbeat.Start(
            token => WriteHeartbeatAsync(context, token),
            StreamHeartbeatInterval,
            logger,
            "agent-stream",
            traceId,
            cancellationToken);
        // 尽早下发 conversationId：客户端在流式中止（如暂停/停止）时也能获知真实会话 ID，
        // 否则首次会话被中止后前端不知道会话 ID，后续输入会被当成新会话。
        await WriteSseEventAsync(
            context,
            "conversation",
            JsonSerializer.Serialize(new { conversationId, turnId, traceId }, JsonOptions),
            cancellationToken).ConfigureAwait(false);
        for (; available; available = await enumerator.MoveNextAsync().ConfigureAwait(false))
        {
            AgentStreamEvent streamEvent = enumerator.Current;
            if (streamEvent.Type == AgentStreamEventType.Usage)
            {
                usage = streamEvent.Usage;
                contextWindow = streamEvent.ContextWindow;
                modelId = streamEvent.ModelId;
                turnTraceId = streamEvent.TraceId;
                continue;
            }

            string eventName = streamEvent.Type switch
            {
                AgentStreamEventType.RuntimeStarted => "runtime",
                AgentStreamEventType.Compaction => "compaction",
                AgentStreamEventType.ExecutionStatus => "execution_status",
                AgentStreamEventType.Reasoning => "reasoning",
                AgentStreamEventType.ToolCall => "tool_call",
                AgentStreamEventType.ToolResult => "tool_result",
                AgentStreamEventType.PlanUpdated => "plan_updated",
                AgentStreamEventType.ApprovalRequested => "approval_requested",
                AgentStreamEventType.ApprovalResolved => "approval_resolved",
                AgentStreamEventType.TitleUpdated => "title_updated",
                _ => "content"
            };
            string data = JsonSerializer.Serialize(new
            {
                turnId,
                traceId,
                step = streamEvent.Step,
                status = streamEvent.Status,
                queueMilliseconds = streamEvent.QueueMilliseconds,
                runtime = streamEvent.Runtime,
                compaction = streamEvent.Compaction,
                content = streamEvent.Content,
                title = streamEvent.Title,
                toolName = streamEvent.ToolName,
                toolCallId = streamEvent.ToolCallId,
                toolArguments = streamEvent.ToolArguments,
                approvalId = streamEvent.ApprovalId,
                approvalState = streamEvent.ApprovalState,
                expiresAt = streamEvent.ApprovalExpiresAt
            }, JsonOptions);
            await heartbeat.WriteAsync(
                token => WriteSseEventAsync(context, eventName, data, token),
                cancellationToken).ConfigureAwait(false);
        }

        // 以取消收尾时带上 status:"Cancelled"，不另发 error 事件；正常结束的载荷保持原样。
        string? status = completionStatus?.Invoke();
        object donePayload = status is null
            ? new { done = true, usage, contextWindow, modelId, conversationId, turnId, traceId = turnTraceId ?? traceId }
            : new { done = true, status, usage, contextWindow, modelId, conversationId, turnId, traceId = turnTraceId ?? traceId };
        string done = JsonSerializer.Serialize(donePayload, JsonOptions);
        await WriteSseEventAsync(context, "done", done, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteHeartbeatAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        await context.Response.WriteAsync(": heartbeat\n\n", cancellationToken).ConfigureAwait(false);
        await context.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteSseEventAsync(
        HttpContext context,
        string eventName,
        string data,
        CancellationToken cancellationToken)
    {
        await context.Response.WriteAsync(
            $"event: {eventName}\ndata: {data}\n\n",
            cancellationToken).ConfigureAwait(false);
        await context.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
