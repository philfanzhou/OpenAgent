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

    /// <summary>
    /// 启动本轮 Engine 侧审计 span，仅当当前 Activity 不是<b>本进程自己</b>建的 span 时。
    /// </summary>
    /// <remarks>
    /// 两种"已有 Activity"要区别对待：
    /// <list type="bullet">
    ///   <item>流式路径的 <c>OpenAgent.ConversationRun</c>：由 <see cref="TurnSource"/>（或同名的宿主
    ///   source）创建、本进程拥有，直接复用——工具 span 已正确挂在它下面。</item>
    ///   <item>同步 /chat 路径：Router 经 traceparent 传入的 HTTP span 在本进程只是<b>副本</b>，
    ///   写在它上面的标签不随本进程导出，Engine 的工具/模型子 span 也就没有会话身份——审计台按
    ///   会话只能看到 Router 那一个 span，看不到过程。此时以它为父级新建本进程拥有的 span。</item>
    /// </list>
    /// 判据是 <see cref="Activity.Source"/> 的名字：本进程的 ActivitySource 让 Activity 成为本进程
    /// 可导出的 span；ASP.NET 从 traceparent 重建的 span 其 Source 是框架的 instrumentation source。
    /// 按名字而非引用比较，因为宿主在另一处也创建了同名的 <c>OpenAgent.Engine</c> source。
    /// </remarks>
    internal static Activity? BeginTurn()
    {
        Activity? current = Activity.Current;
        // No current span (HTTP request span absent, or running on a detached thread): own the turn.
        if (current is null)
        {
            return TurnSource.StartActivity("OpenAgent.ConversationTurn", ActivityKind.Internal);
        }

        // Already inside a span this process created (streaming producer): reuse it.
        if (string.Equals(current.Source.Name, TurnSource.Name, StringComparison.Ordinal))
        {
            return null;
        }

        // A span propagated from upstream (Router's HTTP span via traceparent) is only a copy here;
        // tags written onto it are not exported by this process. Own a turn span beneath it so
        // Engine's identity, content and child tool/model spans all reach the audit pipeline.
        return current.IdFormat == ActivityIdFormat.W3C
            ? TurnSource.StartActivity("OpenAgent.ConversationTurn", ActivityKind.Internal,
                new ActivityContext(current.TraceId, current.SpanId, current.ActivityTraceFlags, current.TraceStateString))
            : TurnSource.StartActivity("OpenAgent.ConversationTurn", ActivityKind.Internal);
    }

    /// <summary>写入目标：当前 Activity（<see cref="BeginTurn"/> 建的回合 span，或宿主自建的可导出 span）。</summary>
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
