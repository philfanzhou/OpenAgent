using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using OpenAgent.Application.Conversation.History;
using OpenAgent.Application.Tooling.Abstractions;
using OpenAgent.Application.Tooling.Invocation;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;

namespace OpenAgent.Application.Execution;

internal sealed class RuntimePreparationScope(
    PlatformChatHistory history,
    ILogger logger) : IAsyncDisposable
{
    internal IConversationTurnWriter? TurnWriter { get; init; }
    /// <summary>
    /// 平台侧产生的轮次事件（审批请求/收敛）通道：执行器把它与运行时驱动事件
    /// 合并进 SSE 流；Dispose 时完成通道以释放等待方。
    /// </summary>
    internal Channel<AgentStreamEvent> TurnEvents { get; } = Channel.CreateUnbounded<AgentStreamEvent>(
        new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = false });
    internal List<AgentFeature> Features { get; } = [];
    /// <summary>本轮 Exclusive 工具共享的串行门；随轮次释放。</summary>
    internal SemaphoreSlim ExclusiveGate { get; } = new(1, 1);
    internal AgentTurnContext Context { get; set; } = new();
    internal RuntimeInvocation InvocationRequest { get; set; } = null!;
    private readonly StringBuilder _text = new();
    private readonly StringBuilder _reasoning = new();
    private readonly List<ChatMessage> _tools = [];
    private TokenUsage? _usage;
    private bool _completed;

    internal string? PreferenceVersion { private get; set; }
    internal string? HistoryCheckpoint => history.Checkpoint is { } value ? value + PreferenceVersion : null;

    internal async Task<string?> CommitAsync(CancellationToken ct)
    {
        await CompleteAsync(ct).ConfigureAwait(false);
        return InvocationRequest.HistoryCheckpoint is null ? null : HistoryCheckpoint;
    }

    internal AgentStreamEvent Observe(AgentStreamEvent item)
    {
        switch (item.Type)
        {
            case AgentStreamEventType.RuntimeStarted when item.Runtime is { } runtime:
                history.Runtime = runtime;
                break;
            case AgentStreamEventType.Content:
                _text.Append(item.Content);
                history.AppendPartial(item.Content ?? string.Empty);
                break;
            case AgentStreamEventType.Reasoning:
                _reasoning.Append(item.Content);
                history.AppendPartialReasoning(item.Content ?? string.Empty);
                break;
            case AgentStreamEventType.ToolCall when item.ToolCallId is { } id && item.ToolName is { } name:
                IDictionary<string, object?> arguments = item.ToolArguments as IDictionary<string, object?> ?? new Dictionary<string, object?>();
                history.AppendToolCall(name, id, arguments);
                for (int index = _tools.Count - 1; index >= 0; index--)
                {
                    if (HasToolCallWithId(_tools[index], id))
                    {
                        _tools.RemoveAt(index);
                    }
                }
                _tools.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(id, name, arguments)]));
                break;
            case AgentStreamEventType.ToolResult when item.ToolCallId is not null:
                history.AppendToolResult(item.ToolCallId, item.Content);
                _tools.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(item.ToolCallId, item.Content)]));
                break;
            case AgentStreamEventType.Compaction when item.Compaction is { } compaction:
                item = item with { Compaction = history.ObserveCompaction(compaction) };
                break;
            // SSE 下发与落库使用同一份标题，避免前端先显示原文、刷新后再跳变。
            case AgentStreamEventType.TitleUpdated when item.Title is { } title && history.StageTitle(title) is { } staged:
                item = item with { Title = staged };
                break;
            case AgentStreamEventType.Usage:
                history.ContextWindow = item.ContextWindow;
                _usage = item.Usage;
                break;
        }
        return item;
    }

    internal async Task CompleteAsync(CancellationToken ct)
    {
        if (_completed)
        {
            return;
        }
        List<AIContent> content = [];
        if (_reasoning.Length > 0)
        {
            content.Add(new TextReasoningContent(_reasoning.ToString()));
        }
        content.Add(new TextContent(_text.ToString()));
        List<ChatMessage> responses = [.. _tools, new(ChatRole.Assistant, content)];
        for (int featureIndex = 0; featureIndex < Features.Count; featureIndex++)
        {
            IReadOnlyList<IAgentContextProvider> providers = Features[featureIndex].ContextProviders;
            for (int providerIndex = 0; providerIndex < providers.Count; providerIndex++)
            {
                await providers[providerIndex].InvokedAsync(Context, responses, ct).ConfigureAwait(false);
            }
        }
        history.StageCompletion(responses);
        await history.CompleteAsync(_usage, InvocationRequest.Profile.Model.ModelId, ct).ConfigureAwait(false);
        TurnWriter?.Finish("completed");
        _completed = true;
    }

    internal async Task FailAsync(Exception error)
    {
        if (_completed)
        {
            return;
        }
        // 请求 token 已取消时仍需落库部分正文和最终状态；沿用平台的有界存储清理路径。
        try
        {
            await history.PersistFailureAsync(error).ConfigureAwait(false);
        }
        catch (Exception persistenceError)
        {
            logger.LogError("Could not persist interrupted ACP turn ({ErrorType})", persistenceError.GetType().Name);
        }
    }

    public async ValueTask DisposeAsync()
    {
        TurnEvents.Writer.TryComplete();
        await DisposeResourceAsync(history).ConfigureAwait(false);
        for (int index = Features.Count - 1; index >= 0; index--)
        {
            await DisposeResourceAsync(Features[index]).ConfigureAwait(false);
        }
        ExclusiveGate.Dispose();
    }

    private static bool HasToolCallWithId(ChatMessage message, string callId)
    {
        IList<AIContent> contents = message.Contents;
        for (int index = 0; index < contents.Count; index++)
        {
            if (contents[index] is FunctionCallContent call && call.CallId == callId)
            {
                return true;
            }
        }
        return false;
    }

    private async ValueTask DisposeResourceAsync(IAsyncDisposable resource)
    {
        try
        {
            await resource.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // 单个清理失败不能跳过其他资源，也不能覆盖原始执行异常。
            logger.LogWarning("ACP turn resource cleanup failed ({ErrorType})", error.GetType().Name);
        }
    }
}
