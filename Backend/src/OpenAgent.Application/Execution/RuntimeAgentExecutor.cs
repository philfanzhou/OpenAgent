using System.Runtime.CompilerServices;
using System.Text;
using System.Diagnostics;
using Microsoft.Extensions.Options;
using OpenAgent.Application.Execution.Admission;
using OpenAgent.Application.Conversation;
using OpenAgent.Application.Observability;
using OpenAgent.Capabilities.Files.Requests;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Application.Execution;

/// <summary>平台执行协调：身份/模型授权、文件、历史与事件持久化不下放给外部 Agent。</summary>
public sealed class RuntimeAgentExecutor
{
    private readonly IAgentRuntimeResolver _profiles;
    private readonly IReadOnlyDictionary<string, IAgentRuntimeDriver> _drivers;
    private readonly ConversationAgentResolver _conversations;
    private readonly FileAssetRequestResolver _files;
    private readonly RuntimePreparation _preparation;
    private readonly TurnAuditWarning _auditWarning;
    private readonly TurnAdmission _admission;
    private readonly AdmissionOptions _limits;
    private readonly IRuntimeProfileRepository? _runtimes;
    private readonly IConfiguredRuntimeProfiles? _configuredRuntimes;
    private readonly IFileAssetService? _fileReader;

    internal RuntimeAgentExecutor(
        IAgentRuntimeResolver profiles,
        IEnumerable<IAgentRuntimeDriver> drivers,
        ConversationAgentResolver conversations,
        FileAssetRequestResolver files,
        RuntimePreparation preparation,
        TurnAuditWarning auditWarning,
        TurnAdmission admission,
        IOptions<AdmissionOptions> limits,
        IRuntimeProfileRepository? runtimes = null,
        IConfiguredRuntimeProfiles? configuredRuntimes = null,
        IFileAssetService? fileReader = null)
    {
        _profiles = profiles;
        _drivers = drivers.ToDictionary(driver => driver.Provider, StringComparer.Ordinal);
        _conversations = conversations;
        _files = files;
        _preparation = preparation;
        _auditWarning = auditWarning;
        _admission = admission;
        _limits = limits.Value;
        _runtimes = runtimes;
        _configuredRuntimes = configuredRuntimes;
        _fileReader = fileReader;
    }

    public async Task<AgentResponse> ExecuteAsync(AgentRequest request, IAgentUserContext user, CancellationToken cancellationToken)
    {
        StringBuilder content = new();
        AgentStreamEvent? usage = null;
        // 未指定会话时在此生成并显式传入，使执行器内的 turn.ConversationId 与回传值必然一致；
        // 不依赖流式事件携带，也不改写驱动层的终态事件（SSE 契约由回归门禁守护）。
        string conversationId = request.ConversationId ?? Guid.NewGuid().ToString("N");
        AgentRequest executionRequest = request.ConversationId is null ? request.WithConversationId(conversationId) : request;
        await foreach (AgentStreamEvent item in ExecuteEventsAsync(executionRequest, user, "sync", cancellationToken).ConfigureAwait(false))
        {
            if (!string.IsNullOrEmpty(item.ConversationId)) conversationId = item.ConversationId;
            if (item.Type == AgentStreamEventType.Content)
            {
                content.Append(item.Content);
            }
            if (item.Type == AgentStreamEventType.Usage)
            {
                usage = item;
            }
        }
        return new AgentResponse
        {
            Content = content.ToString(),
            TokenUsage = usage?.Usage,
            ModelId = usage?.ModelId,
            TraceId = usage?.TraceId,
            ConversationId = conversationId,
            Success = true
        };
    }

    public IAsyncEnumerable<AgentStreamEvent> ExecuteStreamingAsync(AgentRequest request, IAgentUserContext user, CancellationToken cancellationToken) =>
        ExecuteEventsAsync(request, user, "stream", cancellationToken);

    // Agent-bound service and delegated requests retain identity tags only.
    private static bool CanAuditContent(IAgentUserContext user) => !user.Claims.ContainsKey(AgentClaimTypes.Agent);

    private async Task PublishAuditAttachmentsAsync(
        AgentRequest request,
        TurnContext turn,
        CancellationToken cancellationToken)
    {
        try
        {
            // GetReferencedAsync only returns a file once it is bound to the conversation, and that
            // binding normally happens later, when the workspace import runs. Bind first, or every
            // attachment resolves to null here and the audit plane never sees it — which is exactly
            // what happened in production: the model read the file, the console showed no attachment.
            if (_fileReader is not null)
            {
                await _fileReader.EnsureReferencesAsync(request.FileIds, turn.ToFileAssetScope(), cancellationToken).ConfigureAwait(false);
            }
            IReadOnlyList<AuditAttachment> attachments = await AuditAttachmentBuilder.BuildAsync(
                _fileReader, request.FileIds, turn.ToFileAssetScope(), cancellationToken).ConfigureAwait(false);
            if (attachments.Count == 0)
            {
                // Resolved nothing even though files were requested: say so, the console will
                // otherwise show this turn without its files and nobody can tell why.
                _auditWarning.ReportAttachmentsUnresolved(request.FileIds.Count);
            }
            AuditActivityEnrichment.PublishAttachments(attachments);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            // 审计发布失败不影响轮次执行：网关只会看到没有附件标签的 span。
            // 但必须留痕，否则审计台"看不到附件"时无从排查。
            _auditWarning.ReportAttachmentPublishFailure(error.GetType().Name);
        }
    }

    private async IAsyncEnumerable<AgentStreamEvent> ExecuteEventsAsync(
        AgentRequest request,
        IAgentUserContext user,
        string mode,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using EngineMeter.EngineExecutionMeasurement measurement = EngineMeter.StartAgentCall(mode);
        if (string.IsNullOrWhiteSpace(request.Query))
        {
            throw new AgentException(AgentErrorCode.MissingRequiredField, "Query is required.");
        }
        using Activity? auditTurn = AuditActivityEnrichment.BeginTurn();
        await foreach (var item in ExecuteTurnAsync(request, user, measurement, cancellationToken).ConfigureAwait(false))
        {
            try
            {
                yield return item;
            }
            finally
            {
                // 再次 MoveNext / Dispose 时会恢复消费者的执行上下文。继续轮次前重新挂上自建 span。
                if (auditTurn is not null) Activity.Current = auditTurn;
            }
        }
    }

    private async IAsyncEnumerable<AgentStreamEvent> ExecuteTurnAsync(
        AgentRequest request, IAgentUserContext user, EngineMeter.EngineExecutionMeasurement measurement,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string agentId = await _conversations.ResolveAsync(request, user, cancellationToken).ConfigureAwait(false) ?? "default";
        TurnContext turn = new()
        {
            TenantId = user.TenantId ?? string.Empty,
            UserId = user.UserId,
            AgentId = agentId,
            ConversationId = request.ConversationId ?? Guid.NewGuid().ToString("N"),
            ConversationType = request.ConversationType,
            TraceId = string.IsNullOrWhiteSpace(request.TraceId) ? Guid.NewGuid().ToString("N") : request.TraceId
        };
        if (!AuditActivityEnrichment.Publish(turn, user.Username))
        {
            _auditWarning.ReportMissingIdentity();
        }
        if (CanAuditContent(user)) AuditActivityEnrichment.PublishContent(request.Query, null);
        AgentRuntimeProfile profile = await _profiles.ResolveAsync(agentId, request.LlmProfileId ?? string.Empty, user, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(request.RuntimeId))
        {
            IReadOnlyList<RuntimeProfile> configured = _configuredRuntimes?.ListForTenant(turn.TenantId) ?? [];
            RuntimeProfile? runtime = request.RuntimeId == RuntimeProfile.OpenCodeId
                ? RuntimeProfile.OpenCode() : configured.FirstOrDefault(item => item.Id == request.RuntimeId);
            if (runtime == null && !RuntimeProfile.IsBuiltIn(request.RuntimeId) && _runtimes != null)
                runtime = await _runtimes.GetAsync(turn.TenantId, request.RuntimeId, cancellationToken).ConfigureAwait(false);
            if (runtime is null || runtime.TurnTimeoutSeconds is < 1 or > 86400
                || (runtime.Provider != "OpenCode" && !configured.Any(item => item.Provider == runtime.Provider)))
            {
                throw new AgentException(AgentErrorCode.InvalidRequest, "The selected runtime is unavailable.");
            }
            profile.Runtime = runtime;
        }
        if (!_drivers.TryGetValue(profile.Runtime?.Provider ?? "OpenCode", out IAgentRuntimeDriver? driver))
        {
            throw new AgentException(AgentErrorCode.InvalidRequest, "The selected runtime provider is unavailable.");
        }
        // 准入在 Agent、模型与 Runtime 校验之后：被拒绝的请求不占用历史、会话锁和工具准备资源。
        using AdmissionTicket ticket = _admission.Enter(turn.TenantId, cancellationToken, turn.UserId);
        if (ticket.WasQueued)
        {
            yield return new AgentStreamEvent { Type = AgentStreamEventType.ExecutionStatus, Status = "queued", ResolvedAgentId = agentId };
        }
        await ticket.Ready.Task.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Min(_limits.ExecutionTimeoutSeconds,
            profile.Runtime?.TurnTimeoutSeconds ?? _limits.ExecutionTimeoutSeconds)));
        using IConversationTurnWriter? writer = await _preparation.BeginTurnAsync(turn, request.TurnId, request.Query, deadline.Token).ConfigureAwait(false);
        yield return new AgentStreamEvent
        {
            Type = AgentStreamEventType.ExecutionStatus, Status = "started", ResolvedAgentId = agentId,
            QueueMilliseconds = RecordQueueTime(ticket, writer)
        };
        Exception Normalize(Exception error) => error is OperationCanceledException && deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested
            ? new AgentException(AgentErrorCode.RuntimeExecutionTimeout, "Runtime execution exceeded its time limit.") : error;
        await using IAsyncEnumerator<AgentStreamEvent> admitted = ExecuteAdmittedAsync(
            request, user, profile, turn, agentId, measurement, driver, Normalize, writer, deadline.Token).GetAsyncEnumerator();
        while (true)
        {
            bool available;
            try
            {
                available = await admitted.MoveNextAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                Exception failure = Normalize(error);
                if (failure is OperationCanceledException) writer?.Finish("cancelled");
                else writer?.Fail((failure as AgentException)?.ErrorCode.ToString() ?? nameof(AgentErrorCode.InternalError));
                if (!ReferenceEquals(error, failure)) throw failure;
                throw;
            }
            if (!available) break;
            AgentStreamEvent item = admitted.Current;
            TurnStep? step = item.Type is AgentStreamEventType.ToolCall or AgentStreamEventType.ToolResult
                or AgentStreamEventType.ApprovalRequested or AgentStreamEventType.ApprovalResolved or AgentStreamEventType.PlanUpdated
                ? ObserveProgress(writer, item) : null;
            yield return step == null ? item : item with { Step = step };
        }
    }

    // Progress is advisory. Operation reservations and completions still require durable writes.
    private TurnStep? ObserveProgress(IConversationTurnWriter? writer, AgentStreamEvent item)
    {
        try { return writer?.Observe(item); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _auditWarning.ReportProgressFailure(error.GetType().Name);
            return null;
        }
    }

    private long RecordQueueTime(AdmissionTicket ticket, IConversationTurnWriter? writer)
    {
        long elapsed = (long)Stopwatch.GetElapsedTime(ticket.EnqueuedAt, ticket.StartedAt).TotalMilliseconds;
        ObserveProgress(writer, new() { Type = AgentStreamEventType.ExecutionStatus, QueueMilliseconds = elapsed });
        return elapsed;
    }

    private async IAsyncEnumerable<AgentStreamEvent> ExecuteAdmittedAsync(
        AgentRequest request, IAgentUserContext user, AgentRuntimeProfile profile, TurnContext turn, string agentId,
        EngineMeter.EngineExecutionMeasurement measurement, IAgentRuntimeDriver driver, Func<Exception, Exception> normalizeFailure,
        IConversationTurnWriter? writer,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // 审计正文占用当前轮次的名额和超时预算。仅传播上下文时无需读取文件。
        bool allData = Activity.Current?.IsAllDataRequested == true;
        bool auditContent = CanAuditContent(user);
        if (request.FileIds.Count > 0 && (!allData || !auditContent))
        {
            // Attachments were requested but will not reach the audit plane. Say why, once per turn:
            // otherwise the console silently shows this turn without its files.
            _auditWarning.ReportAttachmentsSkipped(request.FileIds.Count, allData, auditContent);
        }
        if (request.FileIds.Count > 0 && allData && auditContent)
        {
            await PublishAuditAttachmentsAsync(request, turn, cancellationToken).ConfigureAwait(false);
        }
        StringBuilder responseText = new();
        AgentRequest resolved = new()
        {
            Query = request.Query,
            AgentId = agentId,
            LlmProfileId = request.LlmProfileId,
            RuntimeId = request.RuntimeId,
            ConversationId = turn.ConversationId,
            ConversationType = request.ConversationType,
            TraceId = turn.TraceId,
            FileIds = request.FileIds
        };
        if (writer == null && resolved.FileIds.Count > 0)
        {
            await _preparation.EnsureConversationAsync(turn, request.Query, cancellationToken).ConfigureAwait(false);
        }
        ResolvedFileRequest attachments = await _files.ResolveAsync(resolved, user, cancellationToken).ConfigureAwait(false);
        await using RuntimePreparationScope scope = await _preparation.CreateAsync(
            profile, turn, user, request.Query, attachments.Files, normalizeFailure, writer, cancellationToken,
            request.ScopeId == null ? null : request.ExternalContext, request.LlmProfileId).ConfigureAwait(false);
        // 驱动事件与平台侧审批事件（scope.TurnEvents）合并：工具挂起等待审批时
        // 驱动流暂停，approval_request/resolved 仍需及时进入 SSE 流。
        IAsyncEnumerator<AgentStreamEvent> events = TurnEventMerge.MergeAsync(
            token => driver.RunAsync(scope.InvocationRequest, token),
            scope.TurnEvents.Reader, cancellationToken).GetAsyncEnumerator();
        using ToolAuditTrail tools = new(turn, user.Username);
        bool finalized = false;
        Exception? failure = null;
        TokenUsage? usage = null;
        AgentStreamEvent? terminal = null;
        try
        {
            while (true)
            {
                AgentStreamEvent item;
                try
                {
                    if (!await events.MoveNextAsync().ConfigureAwait(false))
                    {
                        break;
                    }
                    item = events.Current;
                    item = scope.Observe(item);
                    usage = item.Usage ?? usage;
                }
                catch (Exception error)
                {
                    failure = normalizeFailure(error);
                    if (!ReferenceEquals(failure, error)) throw failure;
                    throw;
                }
                if (item.Type == AgentStreamEventType.Usage)
                {
                    terminal = item;
                }
                else
                {
                    // 审计台展示对话内容：回复文本随流式输出累积，轮次收尾时统一上标签。
                    if (item.Type == AgentStreamEventType.Content && !string.IsNullOrEmpty(item.Content))
                    {
                        responseText.Append(item.Content);
                    }
                    tools.Observe(item);
                    yield return item;
                    // 平台 update_plan 工具的结果同步映射为 PlanUpdated 事件，前端任务
                    // 清单不依赖解析通用工具结果；ACP 原生 plan 更新由驱动事件另行覆盖。
                    if (item is { Type: AgentStreamEventType.ToolResult, ToolName: "update_plan" } plan)
                    {
                        yield return new AgentStreamEvent { Type = AgentStreamEventType.PlanUpdated, Content = plan.Content };
                    }
                }
            }
            try
            {
                await scope.CompleteAsync(cancellationToken).ConfigureAwait(false);
                measurement.Complete(usage);
                finalized = true;
            }
            catch (Exception error)
            {
                failure = normalizeFailure(error);
                if (!ReferenceEquals(failure, error)) throw failure;
                throw;
            }
            // done/usage 只能在保存成功后发送，客户端收到终态即可安全刷新会话。
            // 收尾时把完整问答写上 Activity：审计台由此展示对话内容（网关先掩码再转发）。
            if (CanAuditContent(user))
                AuditActivityEnrichment.PublishContent(request.Query, responseText.ToString());
            yield return terminal ?? new AgentStreamEvent
            {
                Type = AgentStreamEventType.Usage,
                ModelId = profile.Model.ModelId,
                TraceId = turn.TraceId,
                ConversationId = turn.ConversationId,
                Usage = usage
            };
        }
        finally
        {
            try
            {
                // 先确认取消并回收进程/工具，随后才持久化中止状态并释放会话锁。
                // 否则下一轮可能拿到锁，而上一轮工具仍在修改同一会话的数据。
                await events.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                if (!finalized)
                {
                    await scope.FailAsync(failure ?? new OperationCanceledException("Runtime event consumer stopped.")).ConfigureAwait(false);
                }
            }
        }
    }
}
