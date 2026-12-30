using System.Buffers;
using System.Text;
using System.Text.Json;
using OpenAgent.Contracts.Requests;

namespace OpenAgent.Engine.Host.Streaming;

internal static class AgentStreamWriter
{
    private static readonly TimeSpan StreamHeartbeatInterval = TimeSpan.FromSeconds(15);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly byte[] HeartbeatBytes = ": heartbeat\n\n"u8.ToArray();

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
            new { conversationId, turnId, traceId },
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
            var payload = new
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
            };
            await heartbeat.WriteAsync(
                (context, eventName, payload),
                static (state, token) => WriteSseEventAsync(state.context, state.eventName, state.payload, token),
                cancellationToken).ConfigureAwait(false);
        }

        // 以取消收尾时带上 status:"Cancelled"，不另发 error 事件；正常结束的载荷保持原样。
        string? status = completionStatus?.Invoke();
        object donePayload = status is null
            ? new { done = true, usage, contextWindow, modelId, conversationId, turnId, traceId = turnTraceId ?? traceId }
            : new { done = true, status, usage, contextWindow, modelId, conversationId, turnId, traceId = turnTraceId ?? traceId };
        await WriteSseEventAsync(context, "done", donePayload, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteHeartbeatAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        await context.Response.Body.WriteAsync(HeartbeatBytes, cancellationToken).ConfigureAwait(false);
        await context.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteSseEventAsync<TPayload>(
        HttpContext context,
        string eventName,
        TPayload payload,
        CancellationToken cancellationToken)
    {
        using PooledBufferWriter buffer = new();
        int nameByteCount = Encoding.UTF8.GetByteCount(eventName.AsSpan());
        int headerBytes = 14 + nameByteCount;
        Span<byte> header = buffer.GetSpan(headerBytes);
        "event: "u8.CopyTo(header);
        Encoding.UTF8.GetBytes(eventName.AsSpan(), header.Slice(7, nameByteCount));
        "\ndata: "u8.CopyTo(header.Slice(7 + nameByteCount, 7));
        buffer.Advance(headerBytes);

        using (Utf8JsonWriter jsonWriter = new(buffer))
        {
            JsonSerializer.Serialize(jsonWriter, payload, JsonOptions);
            jsonWriter.Flush();
        }

        Span<byte> tail = buffer.GetSpan(2);
        "\n\n"u8.CopyTo(tail);
        buffer.Advance(2);

        await context.Response.Body.WriteAsync(buffer.WrittenMemory, cancellationToken).ConfigureAwait(false);
        await context.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private sealed class PooledBufferWriter : IBufferWriter<byte>, IDisposable
    {
        private byte[] _buffer;
        private int _written;
        private bool _disposed;

        public PooledBufferWriter()
        {
            _buffer = ArrayPool<byte>.Shared.Rent(512);
        }

        public ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, _written);

        public void Advance(int count) => _written += count;

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer.AsMemory(_written);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer.AsSpan(_written);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = Array.Empty<byte>();
            _written = 0;
        }

        private void EnsureCapacity(int sizeHint)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (sizeHint < 0) throw new ArgumentOutOfRangeException(nameof(sizeHint));
            if (_buffer.Length - _written >= sizeHint) return;

            long required = (long)_written + Math.Max(sizeHint, 256);
            int newSize = (int)Math.Min(int.MaxValue, Math.Max((long)_buffer.Length * 2, required));
            byte[] larger = ArrayPool<byte>.Shared.Rent(newSize);
            Buffer.BlockCopy(_buffer, 0, larger, 0, _written);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = larger;
        }
    }
}
