using System.Diagnostics;
using OpenAgent.Contracts.Runtime;

namespace OpenAgent.Application.Observability;

/// <summary>
/// 把轮次身份写入当前 Activity，供 OTLP 导出携带到审计平面。
/// </summary>
/// <remarks>
/// 审计网关收到 trace 后要回答两个问题：这段对话属于谁、属于哪个会话。
/// trace 的 span 上如果没有这些标签，网关只能按时间把它们堆在一起，
/// 无法还原成一次可检索的会话。
///
/// 优先写入当前 Activity（请求 span 或 OpenAgent.ConversationRun）；宿主没有建可导出的
/// span 时由 <see cref="BeginTurn"/> 自建回合 span，保证对话内容不会因父级缺失而丢失。
/// </remarks>
public static class AuditActivityEnrichment
{
    /// <summary>
    /// 与宿主 OTLP 订阅（Engine.Hosting AddSource(OpenTelemetrySource)）同名：
    /// 回合 span 必须可导出，审计内容才能到达审计网关。
    /// </summary>
    private static readonly ActivitySource TurnSource = new("OpenAgent.Engine");

    /// <summary>
    /// 确保本轮对话有一个可导出的审计 span 承载内容。
    /// </summary>
    /// <returns>用于结束该 span 的句柄；复用了宿主已有的 span、或未开启追踪时为空操作。</returns>
    /// <remarks>
    /// 旧实现把内容写到 <c>Activity.Current</c>。HTTP 请求 span 因任何原因缺失时
    /// （<c>Activity.Current</c> 为 null，或为不具名的裸 Activity），整轮提问与回答会被
    /// **静默丢弃**——审计台只剩工具 span，而工具 span 也没有父级可继承，各自成为独立 trace。
    /// 线上日志表现为反复出现
    /// "OTLP trace export is configured but the conversation turn audit identity could not be attached to a span."。
    /// 审计内容不应依赖"碰巧有当前 Activity"。
    /// <para>
    /// 宿主已建了可导出的 span（请求 span，或 <c>OpenAgent.ConversationRun</c>）时直接复用，
    /// 不新建层级——身份标签继续落在宿主的 span 上，既有行为与 span 结构保持不变。
    /// 仅当没有可导出的当前 Activity 时才自建回合 span（作为根），保证内容一定有归属。
    /// </para>
    /// </remarks>
    public static IDisposable BeginTurn()
    {
        if (Target() is not null)
        {
            return new TurnScope(null);
        }

        Activity? activity = TurnSource.StartActivity("OpenAgent.ConversationTurn", ActivityKind.Internal);
        // 同时成为 Activity.Current：审计内容与工具 span 由此获得确定的归属，
        // 工具 span 不再各自成为无父级的独立 trace。
        Activity.Current = activity;
        return new TurnScope(activity);
    }

    private sealed class TurnScope(Activity? activity) : IDisposable
    {
        public void Dispose()
        {
            if (activity is null)
            {
                return;
            }

            if (Activity.Current == activity)
            {
                Activity.Current = activity.Parent;
            }
            activity.Stop();
        }
    }

    /// <summary>写入目标：当前 Activity（宿主已建的 span，或 <see cref="BeginTurn"/> 自建的回合 span）。</summary>
    private static Activity? Target()
    {
        Activity? current = Activity.Current;
        // A bare Activity uses the unnamed default source, which is absent from the host's OTLP subscription.
        return current is null || current.Source.Name.Length == 0 ? null : current;
    }

    /// <summary>
    /// 把 <paramref name="turn"/> 的审计属性写入本轮审计 span。
    /// 返回轮次身份是否写入具名来源的 Activity。
    /// </summary>
    public static bool Publish(TurnContext turn, string? username = null)
    {
        ArgumentNullException.ThrowIfNull(turn);

        Activity? activity = Target();
        if (activity is null)
        {
            return false;
        }

        foreach (KeyValuePair<string, string> attribute in turn.ToAuditAttributes())
        {
            activity.SetTag(attribute.Key, attribute.Value);
        }
        // 登录名让审计台的用户列显示域账号而不是平台内部的用户 UUID；
        // 网关把它列为用户身份属性的首选来源。
        if (!string.IsNullOrEmpty(username))
        {
            activity.SetTag("openagent.username", username);
        }

        activity.SetBaggage(AuditAttributeNames.TraceId, turn.TraceId);
        return !string.IsNullOrWhiteSpace(turn.ConversationId) && !string.IsNullOrWhiteSpace(turn.UserId);
    }

    /// <summary>
    /// 把 Agent 的可读名称写入当前 Activity 的 openagent.agent_name 标签。
    /// </summary>
    public static void PublishAgentName(string? agentName)
    {
        Activity? activity = Activity.Current;
        if (activity is null || string.IsNullOrEmpty(agentName))
        {
            return;
        }

        activity.SetTag("openagent.agent_name", agentName);
    }

    /// <summary>Uses the observation fields masked by the audit gateway.</summary>
    public static void PublishContent(string? query, string? response)
    {
        Activity? activity = Target();
        if (activity is null)
        {
            return;
        }

        if (!string.IsNullOrEmpty(query))
        {
            activity.SetTag("langfuse.observation.input", query);
        }

        if (!string.IsNullOrEmpty(response))
        {
            activity.SetTag("langfuse.observation.output", response);
        }
    }

    /// <summary>
    /// 把当轮附件写入 <c>openagent.attachment.N</c> 标签。审计网关提取内容、
    /// 加密转存后<b>删除</b>这些标签——base64 不会到达 Langfuse。
    /// </summary>
    public static void PublishAttachments(IReadOnlyList<AuditAttachment> attachments)
    {
        if (attachments.Count == 0)
        {
            return;
        }

        Activity? activity = Target();
        if (activity is null)
        {
            return;
        }

        for (int i = 0; i < attachments.Count; i++)
        {
            activity.SetTag($"openagent.attachment.{i}", attachments[i].ToJson());
        }
    }
}
