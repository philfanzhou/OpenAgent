using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Host.Endpoints;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Host.Streaming;
using OpenAgent.Engine.Hosting.Errors;
using OpenAgent.Engine.Hosting.Security;

namespace OpenAgent.Engine.Host.Endpoints.Conversations;

internal static class ConversationEndpoints
{
    private const string ConversationTag = "Conversation";

    internal static void MapConversations(this RouteGroupBuilder group)
    {
        group.MapDirectory();
        group.MapGet("/conversations", ListAsync)
            .WithName("ListConversations")
            .WithTags(ConversationTag);

        group.MapPost("/conversations", CreateAsync)
            .WithName("CreateConversation")
            .WithTags(ConversationTag);

        group.MapGet("/conversations/search", SearchAsync)
            .WithName("SearchConversations")
            .WithTags(ConversationTag);

        group.MapGet("/conversations/{conversationId}", GetAsync)
            .WithName("GetConversation")
            .WithTags(ConversationTag);

        group.MapDelete("/conversations/{conversationId}", DeleteAsync)
            .WithName("DeleteConversation")
            .WithTags(ConversationTag);

        group.MapGet("/conversations/{conversationId}/stream", ResumeStreamAsync)
            .WithName("ResumeConversationStream")
            .WithTags(ConversationTag);

        group.MapPost("/conversations/{conversationId}/branches", BranchAsync)
            .WithName("CreateConversationBranch")
            .WithTags(ConversationTag);

        group.MapPost("/conversations/{conversationId}/cancel", CancelAsync)
            .WithName("CancelConversation")
            .WithTags(ConversationTag);


        group.MapGet("/conversations/{conversationId}/llm-interactions", ListInteractionsAsync)
            .WithName("ListConversationLlmInteractions")
            .WithTags(ConversationTag);
    }

    private static async Task<IReadOnlyList<ConversationRecord>> ListAsync(
        [FromServices] IConversationQueryService queryService,
        HttpContext context,
        [FromQuery] int skip = 0,
        [FromQuery] int take = 20,
        CancellationToken cancellationToken = default)
    {
        return await queryService.ListConversationsAsync(
            AgentEndpointRequestMapper.RequireTenant(context),
            skip,
            take,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 显式创建空会话。会话归属当前用户，Agent 必须存在且当前身份可用；
    /// 委托/服务身份只能为自己绑定的 Agent 建会话（与续聊的归属检查一致）。
    /// </summary>
    private static async Task<Results<Created<ConversationRecord>, ProblemHttpResult>> CreateAsync(
        [FromBody] CreateConversationRequest? request,
        [FromServices] IConversationStore store,
        [FromServices] IAgentConfigProvider configProvider,
        [FromServices] IRoleAccessStore roles,
        [FromServices] IOptions<ConversationStoreOptions> options,
        HttpContext context,
        CancellationToken cancellationToken = default)
    {
        IAgentUserContext user = context.GetAgentRequest().User;
        string tenantId = AgentEndpointRequestMapper.RequireTenant(context);

        string? agentId = string.IsNullOrWhiteSpace(request?.AgentId)
            ? context.Request.Headers["X-Agent-Id"].FirstOrDefault()
            : request.AgentId.Trim();
        // 委托/服务身份已经绑定 Agent：未显式指定时沿用绑定的 Agent，不能创建归属其它 Agent 的会话（防探测，沿用 404）。
        if (user.Claims.TryGetValue(AgentClaimTypes.Agent, out string? bound))
        {
            if (string.IsNullOrWhiteSpace(agentId)) agentId = bound;
            if (!string.Equals(agentId, bound, StringComparison.Ordinal))
                return TypedResults.Problem(AgentProblemDetails.NotFound("Conversation was not found.", context));
        }
        if (string.IsNullOrWhiteSpace(agentId))
            return TypedResults.Problem(AgentProblemDetails.Invalid("agentId is required", context));

        IReadOnlyList<AgentSummary> agents = await configProvider.ListAgentsAsync(tenantId, cancellationToken).ConfigureAwait(false);
        IAgentAccessBoundary? boundary = context.RequestServices.GetService<IAgentAccessBoundary>();
        bool usable = agents.Any(agent => string.Equals(agent.AgentId, agentId, StringComparison.Ordinal))
            && (boundary == null || boundary.Allows(user, agentId))
            && (await roles.FindDeniedAgentsAsync(tenantId, user.PlatformIdentity, [agentId], cancellationToken)
                .ConfigureAwait(false)).Count == 0;
        if (!usable)
            return TypedResults.Problem(AgentProblemDetails.NotFound("Agent was not found.", context));

        ConversationRecord record = new()
        {
            ConversationId = Guid.NewGuid().ToString(),
            TenantId = tenantId,
            UserId = user.UserId ?? "anonymous",
            Type = ConversationType.User,
            AgentId = agentId,
            TraceId = context.GetAgentRequest().TraceId,
            Status = ConversationStatus.Completed,
            Version = 1,
            MessageCount = 0,
            Title = ConversationStoreOptions.TruncateTitle(request?.Title?.Trim(), options.Value.TitleTruncateLength),
            Messages = []
        };
        if (!await store.CreateAsync(record, cancellationToken).ConfigureAwait(false))
            return TypedResults.Problem(AgentProblemDetails.Conflict("Conversation already exists.", context));
        return TypedResults.Created($"/api/v1/agent/conversations/{record.ConversationId}", record);
    }

    private static async Task<Results<Ok<IReadOnlyList<ConversationRecord>>, ProblemHttpResult>> SearchAsync(
        [FromServices] IConversationQueryService queryService,
        HttpContext context,
        [FromQuery] string keyword = "",
        [FromQuery] int skip = 0,
        [FromQuery] int take = 20,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(keyword))
        {
            return TypedResults.Problem(AgentProblemDetails.Invalid("keyword is required", context));
        }

        IReadOnlyList<ConversationRecord> results = await queryService.SearchConversationsAsync(
            AgentEndpointRequestMapper.RequireTenant(context),
            keyword,
            skip,
            take,
            cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(results);
    }

    private static async Task<IResult> DeleteAsync(
        [FromServices] IConversationQueryService queryService,
        [FromServices] ConversationRunRegistry runs,
        HttpContext context,
        string conversationId,
        CancellationToken cancellationToken = default)
    {
        var access = await FindOwnedAsync(queryService, runs, context, conversationId, cancellationToken)
            .ConfigureAwait(false);
        if (access.Failure != null)
            return access.Failure;

        if (access.Run != null)
        {
            access.Run.Cancel();
            await access.Run.Completion.ConfigureAwait(false);
        }

        bool deleted = await queryService.SoftDeleteAsync(
            AgentEndpointRequestMapper.RequireTenant(context),
            conversationId,
            cancellationToken).ConfigureAwait(false);
        return deleted ? TypedResults.NoContent() : TypedResults.NotFound();
    }

    private static async Task<IResult> GetAsync(
        [FromServices] IConversationQueryService queryService,
        [FromServices] ConversationRunRegistry runs,
        [FromServices] IFileAssetService files,
        HttpContext context,
        string conversationId,
        CancellationToken cancellationToken = default,
        [FromServices] IConversationTurnJournal? journal = null)
    {
        var access = await FindOwnedAsync(queryService, runs, context, conversationId, cancellationToken, includeHistory: true)
            .ConfigureAwait(false);
        if (access.Failure != null)
            return access.Failure;

        ConversationRecord WithTurns(ConversationRecord record, bool active)
        {
            var turns = journal?.Read(record.TenantId, record.UserId, record.ConversationId);
            return record with
            {
                Turns = turns,
                Status = !active && turns?.LastOrDefault() is { State: "interrupted" }
                    ? ConversationStatus.Interrupted : record.Status
            };
        }

        if (access.Run == null)
            return TypedResults.Ok(WithTurns(access.Record!, false));

        ConversationRun run = access.Run;
        ConversationRecord record = access.Record ?? new ConversationRecord
        {
            ConversationId = conversationId,
            TenantId = run.User.TenantId!,
            UserId = run.User.UserId,
            Type = run.Request.ConversationType,
            AgentId = run.Request.AgentId,
            TraceId = run.Request.TraceId,
            CreatedAt = run.StartedAt
        };
        List<ConversationMessage> messages = [.. record.Messages];
        string turnId = run.Request.TurnId.ToString("N");
        // Trace IDs can repeat. Only fall back to the input and start time for legacy rows without a turn ID.
        bool IsCurrentInput(ConversationMessage message)
        {
            if (message.Role != "user") return false;
            if (message.Metadata?.Extensions?.GetValueOrDefault("turnId") is { Length: > 0 } storedTurnId)
                return storedTurnId == turnId;
            return message.Timestamp >= run.StartedAt && message.TraceId == run.Request.TraceId
                && message.Content == run.Request.Query;
        }

        if (!messages.Any(IsCurrentInput))
        {
            List<MessageFileMetadata> attachments = [];
            FileAssetScope scope = new()
            {
                TenantId = run.User.TenantId!,
                UserId = run.User.UserId,
                ConversationId = conversationId
            };
            foreach (string fileId in run.Request.FileIds)
            {
                FileAsset? asset = await files.GetAsync(fileId, scope, cancellationToken).ConfigureAwait(false);
                attachments.Add(new MessageFileMetadata(
                    fileId,
                    asset?.FileName ?? fileId,
                    asset?.MediaType ?? "application/octet-stream",
                    asset?.Length ?? 0,
                    asset?.ObjectKey));
            }

            messages.Add(new ConversationMessage
            {
                MessageId = run.Request.TraceId + "-input",
                Sequence = messages.Count == 0 ? 1 : messages.Max(message => message.Sequence) + 1,
                Role = "user",
                Content = run.Request.Query,
                Timestamp = run.StartedAt,
                TraceId = run.Request.TraceId,
                FileIds = run.Request.FileIds,
                Metadata = new ConversationMessageMetadata
                {
                    Files = attachments.Count == 0 ? null : attachments,
                    Extensions = new() { ["turnId"] = turnId }
                }
            });
        }

        if (run.Completion.IsCompleted)
        {
            var finalized = await FindOwnedAsync(queryService, runs, context, conversationId, cancellationToken, includeHistory: true)
                .ConfigureAwait(false);
            if (finalized.Failure != null) return finalized.Failure;
            if (finalized.Run == null) return TypedResults.Ok(WithTurns(finalized.Record!, false));
        }

        return TypedResults.Ok(WithTurns(record with
        {
            Status = ConversationStatus.Running,
            TraceId = run.Request.TraceId,
            UpdatedAt = run.StartedAt,
            LastMessageAt = run.StartedAt,
            MessageCount = messages.Count,
            Messages = messages
        }, true));
    }

    private static async Task<IResult> ResumeStreamAsync(
        [FromServices] IConversationQueryService queryService,
        [FromServices] ConversationRunRegistry runs,
        [FromServices] ILogger<Program> logger,
        HttpContext context,
        string conversationId,
        CancellationToken cancellationToken = default)
    {
        var access = await FindOwnedAsync(queryService, runs, context, conversationId, cancellationToken)
            .ConfigureAwait(false);
        if (access.Failure != null)
            return access.Failure;
        if (access.Run == null)
            return TypedResults.NoContent();

        context.Features.Get<IHttpActivityFeature>()?.Activity.SetTag(AuditAttributeNames.ConversationId, conversationId);
        await AgentStreamWriter.WriteSseStreamAsync(
            context,
            access.Run,
            access.Run.Request.TraceId!,
            conversationId,
            logger,
            cancellationToken).ConfigureAwait(false);
        return TypedResults.Empty;
    }

    private static async Task<IResult> BranchAsync(
        [FromServices] IConversationBranchStore branches, [FromServices] IConversationLock locks,
        [FromServices] ConversationRunRegistry runs, HttpContext context, string conversationId,
        BranchRequest request, CancellationToken cancellationToken)
    {
        string tenant = AgentEndpointRequestMapper.RequireTenant(context);
        await using var handle = await locks.TryAcquireAsync(tenant, conversationId, TimeSpan.FromSeconds(60), cancellationToken)
            .ConfigureAwait(false);
        if (handle is not { IsHeld: true } || runs.Find(tenant, conversationId) != null)
            return TypedResults.Conflict(new { error = "running", detail = "当前会话正在执行，请结束后再创建分支。" });
        BranchResult result = await branches.CreateAsync(tenant, conversationId, request, cancellationToken).ConfigureAwait(false);
        return result.Error switch
        {
            null => TypedResults.Ok(result),
            "not_found" => TypedResults.NotFound(),
            "invalid_request" or "invalid_anchor" => TypedResults.BadRequest(new { result.Error, detail = "消息位置不可用，请刷新后重新选择。" }),
            "write_failed" => TypedResults.Json(new { result.Error, detail = "分支写入未确认，请使用原请求重试。" }, statusCode: StatusCodes.Status503ServiceUnavailable),
            "file_unavailable" => TypedResults.Conflict(new { result.Error, detail = "原消息的附件已失效或不可用，未创建分支。" }),
            "request_conflict" => TypedResults.Conflict(new { result.Error, detail = "请求标识已绑定其他分支，请重新选择。" }),
            _ => TypedResults.Conflict(new { result.Error, detail = "会话未完成或工具执行结果尚未确认，无法创建分支。" })
        };
    }

    private static async Task<IResult> CancelAsync(
        [FromServices] IConversationQueryService queryService,
        [FromServices] ConversationRunRegistry runs,
        HttpContext context,
        string conversationId,
        CancellationToken cancellationToken = default)
    {
        var access = await FindOwnedAsync(queryService, runs, context, conversationId, cancellationToken)
            .ConfigureAwait(false);
        if (access.Failure != null)
            return access.Failure;
        if (access.Run != null)
        {
            access.Run.Cancel();
            await access.Run.Completion.ConfigureAwait(false);
        }

        return TypedResults.NoContent();
    }

    private static async Task<(ConversationRecord? Record, ConversationRun? Run, IResult? Failure)> FindOwnedAsync(
        IConversationQueryService queryService,
        ConversationRunRegistry runs,
        HttpContext context,
        string conversationId,
        CancellationToken cancellationToken,
        bool includeHistory = false)
    {
        string tenantId = AgentEndpointRequestMapper.RequireTenant(context);

        async Task<(ConversationHeader? Header, ConversationRecord? Record)> ReadAsync()
        {
            if (!includeHistory)
            {
                return (await queryService.GetHeaderAsync(tenantId, conversationId, cancellationToken)
                    .ConfigureAwait(false), null);
            }

            ConversationRecord? history = await queryService.GetRecordAsync(
                tenantId, conversationId, cancellationToken).ConfigureAwait(false);
            return (ConversationHeader.FromRecord(history), history);
        }

        ConversationRun? observedRun = runs.Find(tenantId, conversationId);
        var (header, record) = await ReadAsync().ConfigureAwait(false);
        ConversationRun? run = runs.Find(tenantId, conversationId);
        if (observedRun != null && run == null)
        {
            (header, record) = await ReadAsync().ConfigureAwait(false);
        }
        if ((header == null && run == null)
            || (header != null && header.ConversationId != conversationId)
            || header is { IsDeletedByUser: true }
            || (header != null && header.Type != ConversationType.User)
            || (run != null && run.Request.ConversationType != ConversationType.User))
        {
            return (null, null, TypedResults.NotFound());
        }

        string userId = context.GetAgentRequest().User.UserId;
        if ((header != null
                && (!string.Equals(header.TenantId, tenantId, StringComparison.Ordinal)
                    || !string.Equals(header.UserId, userId, StringComparison.Ordinal)))
            || (run != null
                && (!string.Equals(run.User.TenantId, tenantId, StringComparison.Ordinal)
                    || !string.Equals(run.User.UserId, userId, StringComparison.Ordinal))))
        {
            if (context.GetAgentRequest().User.Claims.ContainsKey(AgentClaimTypes.Agent)
                || header?.UserId.StartsWith("oa1_", StringComparison.Ordinal) == true
                || run?.User.UserId.StartsWith("oa1_", StringComparison.Ordinal) == true)
                return (null, null, TypedResults.NotFound());
            return (null, null, TypedResults.Forbid());
        }

        return (record, run, null);
    }

    internal static async Task<Results<Ok<IReadOnlyList<LlmInteractionRecord>>, NotFound, ForbidHttpResult>> ListInteractionsAsync(
        [FromServices] IConversationQueryService queryService,
        [FromServices] ILlmInteractionStore interactions,
        HttpContext context,
        string conversationId,
        [FromQuery] int skip = 0,
        [FromQuery] int take = 50,
        CancellationToken cancellationToken = default)
    {
        string tenantId = AgentEndpointRequestMapper.RequireTenant(context);
        ConversationHeader? record = await queryService.GetHeaderAsync(
            tenantId,
            conversationId,
            cancellationToken).ConfigureAwait(false);
        if (record == null || record.ConversationId != conversationId || record.IsDeletedByUser || record.Type != ConversationType.User)
            return TypedResults.NotFound();

        string userId = context.GetAgentRequest().User.UserId;
        if (!string.Equals(record.TenantId, tenantId, StringComparison.Ordinal)
            || !string.Equals(record.UserId, userId, StringComparison.Ordinal))
            return TypedResults.Forbid();

        IReadOnlyList<LlmInteractionRecord> logs = await interactions.ListAsync(
            record.TenantId,
            conversationId,
            skip,
            Math.Clamp(take, 1, 200),
            cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(logs);
    }
}
