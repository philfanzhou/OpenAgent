using System.Text.Json;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Capabilities.Plan;

/// <summary>
/// update_plan：任务计划工具（对标 Claude Code TodoWrite / Codex update_plan）。
/// 模型每次全量重发步骤列表（这是主流实现的标准做法），因此无需跨调用状态；
/// 计划的最新内容作为工具结果落进会话时间线（刷新即可回放），SSE 侧由执行器
/// 在工具结果处附加 PlanUpdated 事件供前端渲染。
/// </summary>
internal sealed class PlanCapabilitySource : ICapabilitySource
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string Name = "update_plan";
    private const string Description =
        "Record or update the task plan for the current run. "
        + "Create a plan BEFORE starting any task that needs 3 or more steps, and update it whenever a step starts, "
        + "finishes, or the approach changes. Send the FULL list of steps every call (there is no partial update). "
        + "At most one step may be in_progress at a time; mark steps completed as soon as they finish. "
        + "Skip this tool for simple one-step or conversational requests.";
    private const string ParametersJsonSchema = """
        {
          "type": "object",
          "properties": {
            "plan": {
              "type": "array",
              "minItems": 1,
              "maxItems": 20,
              "items": {
                "type": "object",
                "properties": {
                  "step": {
                    "type": "string",
                    "description": "Short imperative description of the step"
                  },
                  "status": {
                    "type": "string",
                    "enum": ["pending", "in_progress", "completed"],
                    "description": "Step status; at most one step may be in_progress"
                  }
                },
                "required": ["step", "status"],
                "additionalProperties": false
              }
            }
          },
          "required": ["plan"],
          "additionalProperties": false
        }
        """;

    // 错误信封约定：code 稳定供程序判别，error/hint 面向模型给出可行动的修正路径。
    private const string InvalidArguments = "invalid_arguments";

    private const string PlanShapeHint = "Example: [{\"step\":\"...\",\"status\":\"pending\"}].";
    private const string AllowedStatusHint = "Allowed status values: pending, in_progress, completed.";

    private const string StatusPending = "pending";
    private const string StatusInProgress = "in_progress";
    private const string StatusCompleted = "completed";

    private static readonly string[] Statuses = [StatusPending, StatusInProgress, StatusCompleted];

    /// <summary>计划参数错误信封：错误码固定为 invalid_arguments，hint 仅在给出修正路径时附带。</summary>
    private static Task<ToolResult> InvalidArgumentsError(string message, string? hint = null) =>
        Task.FromResult(ToolResult.Error(message, InvalidArguments, hint: hint));

    public Task<IReadOnlyList<CapabilityDefinition>> DiscoverAsync(
        string agentId,
        AgentConfig config,
        IAgentUserContext user,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<CapabilityDefinition> definitions =
        [
            new CapabilityDefinition(
                Name,
                Description,
                ParametersJsonSchema,
                AgentResourceType.Tool,
                Name,
                UpdateAsync,
                Concurrency: ToolConcurrency.ReadOnly)
        ];
        return Task.FromResult(definitions);
    }

    private static Task<ToolResult> UpdateAsync(
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken)
    {
        if (!arguments.TryGetValue("plan", out object? planValue) || planValue is null)
        {
            return InvalidArgumentsError(
                "'plan' is a required argument; provide the full list of steps.",
                PlanShapeHint);
        }

        List<(string Step, string Status)> steps = [];
        try
        {
            using JsonDocument document = JsonDocument.Parse(
                JsonSerializer.SerializeToUtf8Bytes(planValue));
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return InvalidArgumentsError(
                    "'plan' must be an array of step objects.",
                    PlanShapeHint);
            }
            foreach (JsonElement item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("step", out JsonElement step)
                    || step.ValueKind != JsonValueKind.String
                    || !item.TryGetProperty("status", out JsonElement status)
                    || status.ValueKind != JsonValueKind.String)
                {
                    return InvalidArgumentsError(
                        "Each plan item must be an object with string 'step' and string 'status'.",
                        AllowedStatusHint);
                }
                string stepText = step.GetString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(stepText))
                {
                    return InvalidArgumentsError("Plan steps must not be empty.");
                }
                steps.Add((stepText, status.GetString() ?? string.Empty));
            }
        }
        catch (JsonException)
        {
            return InvalidArgumentsError(
                "'plan' must be an array of step objects.",
                PlanShapeHint);
        }

        if (steps.Count == 0)
        {
            return InvalidArgumentsError("'plan' must contain at least one step.");
        }
        foreach ((string step, string status) in steps)
        {
            if (!Statuses.Contains(status, StringComparer.Ordinal))
            {
                return InvalidArgumentsError(
                    $"Step '{step}' has invalid status '{status}'.",
                    AllowedStatusHint);
            }
        }
        int inProgress = steps.Count(item => item.Status == StatusInProgress);
        if (inProgress > 1)
        {
            return InvalidArgumentsError(
                $"At most one step may be in_progress at a time (found {inProgress}).",
                "Finish or revert the current step before starting the next one.");
        }

        // 结果即最新计划的快照：进入会话时间线（刷新可回放），SSE 侧由执行器
        // 附加 PlanUpdated 事件。completed/all 的计数帮助模型自检进度。
        return Task.FromResult(ToolResult.Text(JsonSerializer.Serialize(new
        {
            plan = steps.Select(item => new { item.Step, item.Status }).ToArray(),
            completed = steps.Count(item => item.Status == StatusCompleted),
            total = steps.Count
        }, JsonOptions)));
    }
}
