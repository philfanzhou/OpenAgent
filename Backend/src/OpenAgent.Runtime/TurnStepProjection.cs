using System.Text.Json;
using System.Text.RegularExpressions;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Requests;

namespace OpenAgent.Runtime;

/// <summary>Only project structured progress. Never copy prompts, arguments, approval previews or tool output.</summary>
internal static partial class TurnStepProjection
{
    internal static TurnStep? Project(IReadOnlyList<TurnStep> steps, AgentStreamEvent item)
    {
        (string kind, string? id, string state) = item.Type switch
        {
            AgentStreamEventType.ToolCall => ("tool", item.ToolCallId, "running"),
            AgentStreamEventType.ToolResult => ("tool", item.ToolCallId, item.ToolFailed ? "failed" : "completed"),
            AgentStreamEventType.ApprovalRequested => ("approval", item.ApprovalId, "waiting"),
            AgentStreamEventType.ApprovalResolved => ("approval", item.ApprovalId, item.ApprovalState switch
            {
                "Approved" => "approved", "Denied" => "denied", "Cancelled" => "cancelled", "Timeout" => "timeout", _ => "unknown"
            }),
            AgentStreamEventType.PlanUpdated => ("plan", "current", "snapshot"),
            _ => ("", null, "")
        };
        if (string.IsNullOrWhiteSpace(id)) return null;
        TurnStep? prior = steps.FirstOrDefault(step => step.Kind == kind && step.Id == id);
        if (prior is { State: not ("running" or "waiting" or "snapshot") }) return prior;
        IReadOnlyList<TurnPlanItem>? plan = null;
        if (kind == "plan")
        {
            plan = ParsePlan(item.Content);
            if (plan == null || prior?.Plan?.SequenceEqual(plan) == true) return prior;
        }
        string? name = item.ToolName is { Length: > 0 and <= 100 } tool && ToolIdentifier().IsMatch(tool)
            && !IsSensitive(tool) ? tool : prior?.Name;
        return new(kind, id, prior?.Sequence ?? steps.Count + 1, state, name, item.ToolCallId ?? prior?.ToolCallId, plan);
    }

    private static IReadOnlyList<TurnPlanItem>? ParsePlan(string? json)
    {
        if (json is not { Length: > 0 and <= 65536 }) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("plan", out var items)
                || items.ValueKind != JsonValueKind.Array) return null;
            List<TurnPlanItem> result = [];
            foreach (var item in items.EnumerateArray().Take(64))
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("step", out var text)
                    || text.ValueKind != JsonValueKind.String) continue;
                string label = text.GetString()!;
                string? status = item.TryGetProperty("status", out var state) && state.ValueKind == JsonValueKind.String
                    ? state.GetString() : null;
                result.Add(new(label.Length > 160 || IsSensitive(label) ? "…" : label,
                    status is "completed" or "in_progress" or "pending" ? status : "unknown"));
            }
            return result;
        }
        catch (JsonException) { return null; }
    }

    [GeneratedRegex(@"^[\w.:-]+$")]
    private static partial Regex ToolIdentifier();

    [GeneratedRegex(@"(?i)token|password|secret|api[-_ ]?key|authorization|bearer|sk-|private.key|system.prompt|系统提示|密钥|密码|[\r\n]")]
    private static partial Regex Sensitive();

    private static bool IsSensitive(string value)
    {
        if (Sensitive().IsMatch(value)) return true;
        // Only exempt structured names made of short words. Never exempt opaque key material.
        foreach (Match match in LongToken().Matches(value))
            if (!StructuredName().IsMatch(match.Value)) return true;
        return false;
    }

    [GeneratedRegex(@"[A-Za-z0-9_/-]{28,}")]
    private static partial Regex LongToken();

    [GeneratedRegex(@"^(?:[a-z]{2,16}(?:_{1,2}[a-z]{2,16}){2,}|[A-Za-z]{2,20}(?:/[A-Za-z]{2,20}){2,})$")]
    private static partial Regex StructuredName();
}
