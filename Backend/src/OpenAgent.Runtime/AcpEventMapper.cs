using System.Text;
using System.Text.Json;
using OpenAgent.Contracts.Requests;
using OpenAgent.Runtime.Acp.Protocol;

namespace OpenAgent.Runtime;

/// <summary>把协议更新转成既有 SSE 事件；工具状态按 ID 合并，避免结果失去名称或参数。</summary>
/// <param name="toolNamePrefix">
/// harness 给 MCP 工具名加的服务器前缀（如 OpenCode 的 "openagent_"），映射前剥掉以沿用平台工具名；null 表示不剥。
/// </param>
internal sealed class AcpEventMapper(string? toolNamePrefix = null, string? sessionId = null, string? modelId = null)
{
    private const string CompletedStatus = "completed";
    private const string FailedStatus = "failed";
    private readonly Dictionary<string, ToolState> _tools = [];
    private readonly AcpCompactionMapper _compactions = new(sessionId ?? "unknown", modelId);

    /// <summary>
    /// 最近一次 usage_update：Used 为本轮结束时 harness 的上下文占用，Size 为其对端窗口上限。
    /// 只保留最近快照，不计入 TokenUsage。
    /// </summary>
    internal (long Used, long Size)? LastUsage { get; private set; }
    internal ContextWindowSnapshot? ContextWindow => LastUsage is { Used: >= 0, Size: > 0 } snapshot
        ? new(snapshot.Used, snapshot.Size, "acp.usage_update") : null;

    internal IEnumerable<AgentStreamEvent> Map(SessionUpdate update)
    {
        if (update is not (UsageUpdate or CompactionUpdate or CompactionSummaryChunk))
            _compactions.BreakSequence();
        switch (update)
        {
            case AgentMessageChunk { Content: TextContent text }:
                yield return new()
                {
                    Type = AgentStreamEventType.Content,
                    Content = text.Text
                };
                break;
            case AgentThoughtChunk { Content: TextContent text }:
                yield return new()
                {
                    Type = AgentStreamEventType.Reasoning,
                    Content = text.Text
                };
                break;
            // harness 异步生成会话标题后经 session_info_update 推送；未带标题的会话信息更新不产生事件。
            case InfoUpdate { Title.IsDefined: true, Title.IsNull: false } info
                when !string.IsNullOrWhiteSpace(info.Title.Value):
                yield return new()
                {
                    Type = AgentStreamEventType.TitleUpdated,
                    Title = info.Title.Value
                };
                break;
            case ToolCall call:
                ToolState state = new(call.Name ?? call.Title, call.RawInput, call.Content, call.RawOutput);
                _tools[call.ToolCallId] = state;
                bool terminalCall = call.Status is CompletedStatus or FailedStatus;
                yield return Call(call.ToolCallId, state, terminalCall);
                if (terminalCall)
                {
                    state.Completed = true;
                    yield return Result(call.ToolCallId, state, call.Status == FailedStatus);
                }
                break;
            case ToolCallUpdate patch:
                bool first = !_tools.TryGetValue(patch.ToolCallId, out ToolState? current);
                current ??= new(patch.Name.Value ?? patch.Title.Value ?? "tool", null, null, null);
                _tools[patch.ToolCallId] = current;
                string? previousInput = current.Input?.GetRawText();
                string previousName = current.Name;
                if (patch.Name.IsDefined && !patch.Name.IsNull)
                {
                    current.Name = patch.Name.Value!;
                }
                if (patch.RawInput.IsDefined)
                {
                    current.Input = patch.RawInput.IsNull ? null : patch.RawInput.Value;
                }
                if (patch.Content.IsDefined)
                {
                    current.Content = patch.Content.Value;
                }
                if (patch.RawOutput.IsDefined)
                {
                    current.Output = patch.RawOutput.IsNull ? null : patch.RawOutput.Value;
                }
                bool terminalUpdate = patch.Status.Value is CompletedStatus or FailedStatus;
                if (first || previousName != current.Name || (patch.RawInput.IsDefined && previousInput != current.Input?.GetRawText()))
                {
                    yield return Call(patch.ToolCallId, current, terminalUpdate, isUpdate: true);
                }
                if (!current.Completed && terminalUpdate)
                {
                    current.Completed = true;
                    yield return Result(patch.ToolCallId, current, patch.Status.Value == FailedStatus);
                }
                break;
            case PlanUpdate plan:
                yield return new()
                {
                    Type = AgentStreamEventType.PlanUpdated,
                    Content = JsonSerializer.Serialize(new
                    {
                        plan = plan.Entries.Select(entry => new { step = entry.Content, status = entry.Status })
                    })
                };
                break;
            case CompactionUpdate or CompactionSummaryChunk:
                yield return new() { Type = AgentStreamEventType.Compaction, Compaction = _compactions.Map(update) };
                break;
            case UsageUpdate usage:
                LastUsage = (usage.Used, usage.Size);
                if (_compactions.Observe(ContextWindow) is { } enriched)
                    yield return new() { Type = AgentStreamEventType.Compaction, Compaction = enriched };
                break;
        }
    }

    private string Name(string name) => toolNamePrefix is { } prefix && name.StartsWith(prefix, StringComparison.Ordinal)
        ? name[prefix.Length..]
        : name;

    private bool IsBridged(string name) => toolNamePrefix is { } prefix && name.StartsWith(prefix, StringComparison.Ordinal);

    private static string Output(JsonElement output)
    {
        if (output.ValueKind == JsonValueKind.Object && output.TryGetProperty("output", out JsonElement text)
            && text.ValueKind == JsonValueKind.String)
        {
            return text.GetString() ?? string.Empty;
        }
        return output.ValueKind == JsonValueKind.String ? output.GetString() ?? string.Empty : output.GetRawText();
    }

    private AgentStreamEvent Call(string id, ToolState tool, bool terminal, bool isUpdate = false) => new()
    {
        Type = AgentStreamEventType.ToolCall,
        ToolCallId = id,
        ToolName = Name(tool.Name),
        IsBridgedTool = IsBridged(tool.Name),
        IsToolUpdate = isUpdate,
        IsTerminalToolSnapshot = terminal,
        ToolArguments = tool.Input is { ValueKind: JsonValueKind.Object } input
            ? JsonSerializer.Deserialize<Dictionary<string, object?>>(input)
            : new Dictionary<string, object?>()
    };

    private AgentStreamEvent Result(string id, ToolState tool, bool failed) => new()
    {
        Type = AgentStreamEventType.ToolResult,
        ToolCallId = id,
        ToolName = Name(tool.Name),
        IsBridgedTool = IsBridged(tool.Name),
        ToolFailed = failed,
        Content = ResultContent(tool)
    };

    private static string ResultContent(ToolState tool)
    {
        // OpenCode 2 puts rendered output in content and only metadata/error in rawOutput.
        if (tool.Output is { } raw && (raw.ValueKind != JsonValueKind.Object
            || HasNonMetadataOrErrorProperty(raw)))
        {
            return Output(raw);
        }

        ToolCallContent[] items = tool.Content ?? [];
        StringBuilder builder = new();
        for (int i = 0; i < items.Length; i++)
        {
            if (i > 0) builder.Append('\n');
            string part = items[i] switch
            {
                ToolContent { Content: TextContent item } => item.Text,
                ToolDiff diff => diff.NewText,
                ToolTerminal terminal => "Terminal: " + terminal.TerminalId,
                _ => string.Empty
            };
            builder.Append(part);
        }

        string text = builder.ToString();
        return text.Length == 0 && tool.Output is { } fallback ? Output(fallback) : text;
    }

    private static bool HasNonMetadataOrErrorProperty(JsonElement raw)
    {
        foreach (JsonProperty property in raw.EnumerateObject())
        {
            if (!property.NameEquals("metadata") && !property.NameEquals("error")) return true;
        }

        return false;
    }

    private sealed class ToolState(string name, JsonElement? input, ToolCallContent[]? content, JsonElement? output)
    {
        internal string Name = name;
        internal JsonElement? Input = input;
        internal ToolCallContent[]? Content = content;
        internal JsonElement? Output = output;
        internal bool Completed;
    }
}
