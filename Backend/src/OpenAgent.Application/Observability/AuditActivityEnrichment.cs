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
    private static readonly ActivitySource TurnSource = new("OpenAgent.Engine");

    /// <summary>仅在宿主没有具名 span 时启动本轮 span，调用方只负责结束自己创建的 Activity。</summary>
    internal static Activity? BeginTurn() => Target() is null
        ? TurnSource.StartActivity("OpenAgent.ConversationTurn", ActivityKind.Internal)
        : null;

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
