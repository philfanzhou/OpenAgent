using System.Diagnostics;
using System.Text.Json;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;

namespace OpenAgent.Application.Observability;

internal sealed class ToolAuditTrail(TurnContext turn, string? username) : IDisposable
{
    internal const string SourceName = "OpenAgent.Engine";
    private static readonly ActivitySource Source = new(SourceName);
    private readonly Dictionary<string, Activity> _pending = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, string>? _turnAttributes;
    private const int MaxContentChars = 4000;
    private static readonly JsonSerializerOptions ArgumentJsonOptions = new(JsonSerializerDefaults.Web);

    internal void Observe(AgentStreamEvent item)
    {
        if (string.IsNullOrEmpty(item.ToolCallId))
            return;

        if (item.IsBridgedTool)
        {
            if (_pending.Remove(item.ToolCallId, out Activity? redundant))
            {
                // A late ACP name can identify a bridge call after the initial update.
                redundant.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
                redundant.Stop();
            }
            return;
        }
        if (item.Type == AgentStreamEventType.ToolCall)
            StartOrUpdate(item.ToolCallId, item);
        else if (item.Type == AgentStreamEventType.ToolResult && _pending.Remove(item.ToolCallId, out Activity? activity))
        {
            activity.SetTag("langfuse.observation.output", Truncate(item.Content));
            activity.SetTag("openagent.tool.status", item.ToolFailed ? "failed" : "completed");
            activity.Stop();
        }
    }

    private void StartOrUpdate(string callId, AgentStreamEvent item)
    {
        string name = item.ToolName ?? "tool";
        if (!_pending.TryGetValue(callId, out Activity? activity))
        {
            if (item.IsToolUpdate)
                return;
            Activity? parent = Activity.Current;
            activity = Source.StartActivity(name, ActivityKind.Internal);
            if (activity is null)
                return;
            Activity.Current = parent;
            _pending.Add(callId, activity);
            ApplyTurnAttributes(activity);
            activity.SetTag("openagent.username", username ?? string.Empty);
            activity.SetTag("openagent.tool.call_id", callId);
            activity.SetTag("langfuse.observation.type", "tool");
        }

        activity.DisplayName = name;
        activity.SetTag("openagent.tool.name", name);
        activity.SetTag("langfuse.observation.input", Truncate(FormatToolArguments(item)));
    }

    private void ApplyTurnAttributes(Activity activity)
    {
        // TurnContext is immutable for the turn; reuse one attribute map for every tool span.
        IReadOnlyDictionary<string, string> attributes = _turnAttributes ??= turn.ToAuditAttributes();
        if (attributes is Dictionary<string, string> dictionary)
        {
            foreach (KeyValuePair<string, string> tag in dictionary)
            {
                activity.SetTag(tag.Key, tag.Value);
            }
            return;
        }
        foreach (KeyValuePair<string, string> tag in attributes)
        {
            activity.SetTag(tag.Key, tag.Value);
        }
    }

    /// <summary>
    /// 把工具入参渲染成审计台可读的文本。运行时以 <see cref="object"/> 传参，字典、
    /// 匿名对象等复杂值直接 <c>ToString()</c> 只会得到 .NET 类型名
    /// （如 <c>System.Collections.Generic.Dictionary`2[...]</c>），审计员无从判断调用了什么；
    /// 因此非字符串值一律序列化为 JSON，与 <c>RuntimeToolBridge</c> 写入桥接 span 的格式一致。
    /// 无法序列化的值退回类型名，保证标签始终有值。
    /// </summary>
    private static string FormatToolArguments(AgentStreamEvent item)
    {
        object? arguments = item.ToolArguments;
        if (arguments is null)
        {
            return item.Content ?? string.Empty;
        }

        if (arguments is string text)
        {
            return text;
        }

        try
        {
            return JsonSerializer.Serialize(arguments, ArgumentJsonOptions);
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException)
        {
            // 自引用循环等无法序列化的图：保留类型名而不是丢失整条记录。
            return arguments.GetType().FullName ?? string.Empty;
        }
    }

    public void Dispose()
    {
        foreach (Activity activity in _pending.Values)
        {
            activity.SetTag("openagent.tool.status", "aborted");
            activity.Stop();
        }
        _pending.Clear();
    }

    private static string Truncate(string? value) => value is null || value.Length <= MaxContentChars
        ? value ?? string.Empty
        : value[..MaxContentChars] + "…[审计截断]";
}
