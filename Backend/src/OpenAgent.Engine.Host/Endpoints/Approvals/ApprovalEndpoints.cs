using Microsoft.AspNetCore.Mvc;
using OpenAgent.Contracts.Approvals;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Host.Endpoints;
using OpenAgent.Engine.Host.Middleware;

namespace OpenAgent.Engine.Host.Endpoints.Approvals;

/// <summary>
/// 会话内工具审批决策端点：只有会话所有者（同租户+同用户）能批准/拒绝；
/// 重复决策返回当前状态（applied=false），不触发二次执行。
/// </summary>
internal static class ApprovalEndpoints
{
    private const string ConversationTag = "Conversation";

    internal static void MapApprovals(this RouteGroupBuilder group)
    {
        group.MapGet("/conversations/{conversationId}/approvals", ListAsync)
            .WithName("ListConversationApprovals")
            .WithTags(ConversationTag);

        group.MapGet("/conversations/{conversationId}/approvals/{approvalId}", GetAsync)
            .WithName("GetConversationApproval")
            .WithTags(ConversationTag);

        group.MapPost("/conversations/{conversationId}/approvals/{approvalId}/approve", ApproveAsync)
            .WithName("ApproveConversationApproval")
            .WithTags(ConversationTag);

        group.MapPost("/conversations/{conversationId}/approvals/{approvalId}/deny", DenyAsync)
            .WithName("DenyConversationApproval")
            .WithTags(ConversationTag);
    }

    private static async Task<IResult> ListAsync(
        [FromServices] IToolApprovalService approvals,
        HttpContext context,
        string conversationId,
        CancellationToken cancellationToken = default)
    {
        string tenantId = AgentEndpointRequestMapper.RequireTenant(context);
        if (!TryResolveUser(context, out IAgentUserContext? user))
        {
            return TypedResults.Forbid();
        }

        IReadOnlyList<ToolApprovalRecord> records = await approvals.ListAsync(tenantId, conversationId, cancellationToken).ConfigureAwait(false);
        // 列表只回当前用户自己的审批：会话为单用户所有，防御性过滤跨用户记录。
        return TypedResults.Ok<IReadOnlyList<ToolApprovalRecord>>(
            records.Where(record => IsOwner(record, user!)).ToArray());
    }

    private static Task<IResult> GetAsync(
        [FromServices] IToolApprovalService approvals,
        HttpContext context,
        string conversationId,
        string approvalId,
        CancellationToken cancellationToken = default) =>
        RespondAsync(approvals, context, conversationId, approvalId, approved: null, cancellationToken);

    private static Task<IResult> ApproveAsync(
        [FromServices] IToolApprovalService approvals,
        HttpContext context,
        string conversationId,
        string approvalId,
        CancellationToken cancellationToken = default) =>
        RespondAsync(approvals, context, conversationId, approvalId, approved: true, cancellationToken);

    private static Task<IResult> DenyAsync(
        [FromServices] IToolApprovalService approvals,
        HttpContext context,
        string conversationId,
        string approvalId,
        CancellationToken cancellationToken = default) =>
        RespondAsync(approvals, context, conversationId, approvalId, approved: false, cancellationToken);

    private static async Task<IResult> RespondAsync(
        IToolApprovalService approvals,
        HttpContext context,
        string conversationId,
        string approvalId,
        bool? approved,
        CancellationToken cancellationToken)
    {
        string tenantId = AgentEndpointRequestMapper.RequireTenant(context);
        if (!TryResolveUser(context, out IAgentUserContext? user))
        {
            return TypedResults.Forbid();
        }

        ToolApprovalRecord? record = await approvals.GetAsync(tenantId, approvalId, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return TypedResults.NotFound();
        }
        if (record.ConversationId != conversationId)
        {
            // 不暴露其他会话的审批存在性。
            return TypedResults.NotFound();
        }
        if (!IsOwner(record, user!))
        {
            return TypedResults.Forbid();
        }

        if (approved is null)
        {
            return TypedResults.Ok(record);
        }
        ToolApprovalDecision? decision = await approvals.DecideAsync(
            tenantId, approvalId, approved.Value, user!.UserId, cancellationToken).ConfigureAwait(false);
        if (decision is null)
        {
            return TypedResults.NotFound();
        }
        if (decision.Approval.State == ToolApprovalState.Pending)
            return TypedResults.Conflict(new { error = "approval_not_local", detail = "当前节点未等待此审批，请刷新会话后重试。" });
        return TypedResults.Ok(decision.Approval);
    }

    private static bool TryResolveUser(HttpContext context, out IAgentUserContext? user)
    {
        user = context.GetAgentRequest().User;
        return user is { IsAuthenticated: true, UserId: not null };
    }

    private static bool IsOwner(ToolApprovalRecord record, IAgentUserContext user) =>
        string.Equals(record.UserId, user.UserId, StringComparison.Ordinal);
}
