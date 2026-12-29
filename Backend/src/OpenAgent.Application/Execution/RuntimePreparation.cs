using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenAgent.Application.Conversation.History;

using OpenAgent.Application.Mapping;
using OpenAgent.Application.Runtime.Agent;
using OpenAgent.Application.Tooling.Abstractions;
using OpenAgent.Application.Tooling.Discovery;
using OpenAgent.Application.Tooling.Invocation;
using OpenAgent.Capabilities.Files.Requests;
using OpenAgent.Capabilities.Security;
using OpenAgent.Contracts.Approvals;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Application.Execution;

/// <summary>复用平台工具和 Skill 的准备逻辑；推理只发生在运行时驱动，不执行任何进程内推理循环。</summary>
internal sealed class RuntimePreparation(
    ConversationHistoryFactory conversations,
    CapabilityToolFactory capabilities,
    IEnumerable<IAgentFeatureFactory> factories,
    FileAssetExecutionContext files,
    FileExchangeContext exchange,
    IAgentAuthorizationService authorization,
    IServiceProvider services,
    IOptions<AgentExecutionOptions> options,
    ILogger<IsolatedToolFunction> logger,
    IConversationTurnJournal? journal = null,
    IToolApprovalService? approvals = null,
    IAccountMemory? memory = null)
{
    internal async Task<IConversationTurnWriter?> BeginTurnAsync(TurnContext turn, Guid turnId, string input, CancellationToken ct)
    {
        if (journal == null || string.IsNullOrEmpty(turn.ConversationId) || string.IsNullOrEmpty(turn.TenantId)
            || turn.ConversationType is ConversationType.Internal or ConversationType.Channel) return null;
        await EnsureConversationAsync(turn, input, ct).ConfigureAwait(false);
        return journal.Begin(turn, turnId, input);
    }

    internal Task EnsureConversationAsync(TurnContext turn, string query, CancellationToken ct)
    {
        return conversations.EnsureConversationAsync(turn, query, ct);
    }

    internal async Task<RuntimePreparationScope> CreateAsync(
        AgentRuntimeProfile profile,
        TurnContext turn,
        IAgentUserContext user,
        string input,
        IReadOnlyList<FileAsset> attachments,
        Func<Exception, Exception> normalizeFailure,
        IConversationTurnWriter? writer,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? reference = null,
        string? requestedLlmProfileId = null)
    {
        files.Set(turn);
        PlatformChatHistory history = conversations.Create(turn, profile.Model.ModelId, input, attachments, profile.Model.Modality == ModelModality.Multimodal, writer?.TurnId);
        history.ModelReference = reference;
        // Restore the user's choice separately from the connection used by this turn.
        history.LlmProfileId = string.IsNullOrWhiteSpace(requestedLlmProfileId) ? string.Empty : requestedLlmProfileId;
        history.EffectiveLlmProfileId = profile.LlmProfileId;
        RuntimePreparationScope scope = new(history, logger) { TurnWriter = writer };
        // 历史加载、平台工具发现与各 feature 工厂互不依赖（EF 仓储均按调用创建独立
        // DbContext），并行执行消除串行等待；结果仍按注册顺序合并，保持顺序与串行一致。
        // 任务在 try 内增量收集：工厂同步抛出时已启动的任务仍能进入统一的失败回收。
        Task<IReadOnlyList<AITool>>? discovery = null;
        List<Task<AgentFeature>> created = [];
        // 所有权唯一登记：成功产物（按对象身份）只进 scope.Features 一次；合并中途
        // 失败（provider/PrepareTool/重复工具名等）时，catch 只接管尚未登记的产物，
        // 保证每个 feature 资源恰好释放一次。
        HashSet<AgentFeature> owned = new(ReferenceEqualityComparer.Instance);
        void TakeOwnership(AgentFeature feature)
        {
            if (owned.Add(feature))
            {
                scope.Features.Add(feature);
            }
        }
        try
        {
            discovery = capabilities.CreateAsync(profile.AgentId, profile.Config, user, ct);
            foreach (IAgentFeatureFactory factory in factories)
            {
                created.Add(factory.CreateAsync(profile.AgentId, profile.Config, user, ct));
            }
            ChatMessage message = await history.CreateUserMessageAsync(ct).ConfigureAwait(false);
            List<ChatMessage> prior = await history.LoadAsync(ct).ConfigureAwait(false);
            List<AITool> tools = [.. await discovery.ConfigureAwait(false)];
            AgentFeature[] features = await Task.WhenAll(created).ConfigureAwait(false);
            AgentTurnContext context = new()
            {
                Instructions = profile.Config.Instructions
            };
            context.Messages.AddRange(prior);
            context.Messages.Add(message);
            List<RuntimeSkill> skills = [];
            List<RuntimeMcpServer> mcpServers = [];
            foreach (AgentFeature feature in features)
            {
                TakeOwnership(feature);
                tools.AddRange(feature.Tools);
                skills.AddRange(feature.Skills);
                mcpServers.AddRange(feature.McpServers);
                foreach (IAgentContextProvider provider in feature.ContextProviders)
                {
                    context = await provider.InvokingAsync(context, ct).ConfigureAwait(false);
                }
            }
            // 上下文压缩由 OpenCode 原生负责（单轮内自压缩并上报 compaction_update）；
            // 平台不再创建摘要客户端或执行自动/手动压缩。
            tools.AddRange(context.Tools ?? []);
            List<RuntimeTool> exported = [];
            HashSet<string> names = new(StringComparer.Ordinal);
            foreach (AITool tool in tools)
            {
                AITool prepared = tool;
                foreach (AgentFeature feature in scope.Features)
                {
                    prepared = feature.PrepareTool?.Invoke(prepared) ?? prepared;
                }
                AgentExecutionOptions policy = options.Value;
                ToolApprovalPolicy? approvalPolicy = (AITool)prepared is IToolApprovalProvider approvalProvider
                    ? approvalProvider.Approval
                    : null;
                AIFunction function = (AIFunction)IsolatedToolFunction.Wrap(prepared,
                    policy.ToolCallTimeoutSeconds > 0 ? TimeSpan.FromSeconds(policy.ToolCallTimeoutSeconds) : Timeout.InfiniteTimeSpan,
                    ToolResultBudgets.Resolve(policy, tool.Name),
                    ToolConcurrencyRules.Resolve(tool), scope.ExclusiveGate, logger, scope.TurnWriter);
                if (!names.Add(function.Name))
                {
                    throw new InvalidOperationException("Duplicate runtime tool name: " + function.Name);
                }
                exported.Add(new RuntimeTool(function.Name, function.Description ?? string.Empty, function.JsonSchema.GetRawText(), async (arguments, token) =>
                {
                    // 每次调用重新查授权，避免 tools/list 之后权限变化仍沿用旧授权。
                    await authorization.EnsureAuthorizedAsync(profile.AgentId, AgentResourceType.Tool, function.Name, "invoke", user, token).ConfigureAwait(false);
                    await authorization.EnsureAuthorizedAsync(profile.AgentId, AgentResourceType.Function, function.Name, "invoke", user, token).ConfigureAwait(false);
                    if (approvalPolicy is not null && approvals is not null)
                    {
                        return await InvokeWithApprovalAsync(
                            function, arguments, approvalPolicy, scope, turn, user, approvals, policy, token).ConfigureAwait(false);
                    }
                    object? result = await function.InvokeAsync(new AIFunctionArguments(arguments.ToDictionary(item => item.Key, item => item.Value)) { Services = services }, token).ConfigureAwait(false);
                    return ToolResultText.Render(result) ?? string.Empty;
                }));
            }
            scope.Context = context;
            RuntimeMessage[] messages = ToRuntimeMessages(context.Messages);
            // Account text remains user input. Never grant it system or tool authority.
            bool memoryUnavailable = false;
            if (memory != null && user.IsAuthenticated && turn.ConversationType == ConversationType.User
                && !string.IsNullOrWhiteSpace(turn.TenantId) && !string.IsNullOrWhiteSpace(turn.UserId)
                && user.TenantId == turn.TenantId && user.UserId == turn.UserId
                && messages is [.., { Role: "user" }])
            {
                string? note = null;
                try { note = await memory.ReadAsync(turn.TenantId, turn.UserId, ct).ConfigureAwait(false); }
                catch (Exception error) when (error is System.Data.Common.DbException or TimeoutException)
                {
                    memoryUnavailable = true;
                    logger.LogWarning("Account memory unavailable ({ErrorType}).", error.GetType().Name);
                }
                if (note != null)
                {
                    scope.PreferenceVersion = ":" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(note)));
                    messages[^1] = messages[^1] with { Content = $"User preferences: {JsonSerializer.Serialize(note)}\n\n{messages[^1].Content}" };
                }
            }
            scope.InvocationRequest = new RuntimeInvocation(profile, turn, context.Instructions ?? string.Empty,
                messages, exported, skills, mcpServers)
            {
                Username = user.Username,
                // 自定义 Provider 可改写非持久化上下文，此时维持完整历史的新会话路径。
                HistoryCheckpoint = memoryUnavailable || features.Any(feature => feature.ContextProviders.Count > 0) ? null : scope.HistoryCheckpoint,
                CommitAsync = scope.CommitAsync,
                PrepareFilesAsync = exchange.Enabled
                    ? (workspace, token) => exchange.PrepareAsync(workspace, attachments, token)
                    : null
            };
            return scope;
        }
        catch (Exception error)
        {
            // 并行启动的任务可能在失败点之后才完成；等待全部落地并接管尚未登记的
            // 产物（已登记的不会重复加入），由统一释放路径按逆序恰好回收一次。
            if (discovery is not null)
            {
                _ = await ObserveAsync(discovery).ConfigureAwait(false);
            }
            foreach (Task<AgentFeature> task in created)
            {
                if (await ObserveAsync(task).ConfigureAwait(false) is { } feature)
                {
                    TakeOwnership(feature);
                }
            }
            await scope.FailAsync(normalizeFailure(error)).ConfigureAwait(false);
            await scope.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<T?> ObserveAsync<T>(Task<T> task)
    {
        try
        {
            return await task.ConfigureAwait(false);
        }
        catch (Exception)
        {
            return default;
        }
    }

    private static RuntimeMessage[] ToRuntimeMessages(IReadOnlyList<ChatMessage> messages)
    {
        if (messages.Count == 0)
        {
            return Array.Empty<RuntimeMessage>();
        }
        RuntimeMessage[] result = new RuntimeMessage[messages.Count];
        for (int index = 0; index < result.Length; index++)
        {
            result[index] = ToRuntimeMessage(messages[index]);
        }
        return result;
    }

    private static RuntimeMessage ToRuntimeMessage(ChatMessage message)
    {
        string? baseText = message.Text;
        StringBuilder? text = null;
        List<RuntimeAttachment>? attachments = null;
        IList<AIContent> contents = message.Contents;
        for (int index = 0; index < contents.Count; index++)
        {
            switch (contents[index])
            {
                case FunctionCallContent call:
                    text ??= new StringBuilder(baseText);
                    text.AppendLine().Append("Tool call ").Append(call.Name).Append(": ").Append(JsonSerializer.Serialize(call.Arguments));
                    break;
                case FunctionResultContent result:
                    text ??= new StringBuilder(baseText);
                    text.AppendLine().Append("Tool result ").Append(result.CallId).Append(": ").Append(ToolResultText.Render(result.Result));
                    break;
                case DataContent data:
                    attachments ??= [];
                    attachments.Add(new RuntimeAttachment(data.MediaType, data.Data));
                    break;
            }
        }
        return new RuntimeMessage(
            message.Role.Value,
            text?.ToString() ?? baseText ?? string.Empty,
            attachments is null ? Array.Empty<RuntimeAttachment>() : attachments.ToArray());
    }

    /// <summary>
    /// 需审批工具的执行路径：授权通过后先创建 Pending 记录、把 approval_request
    /// 事件写进轮次事件通道（执行器合并进 SSE 流），再挂起等待决策。
    /// 批准→执行一次并回写执行结果；拒绝/超时/取消→返回工具错误信封，不执行。
    /// 等待发生在 IsolatedToolFunction（单次调用超时与独占门）之外，
    /// 审批等待不占用工具调用超时预算，也不阻塞其他工具调用。
    /// </summary>
    private async Task<string> InvokeWithApprovalAsync(
        AIFunction function,
        IReadOnlyDictionary<string, object?> arguments,
        ToolApprovalPolicy approvalPolicy,
        RuntimePreparationScope scope,
        TurnContext turn,
        IAgentUserContext user,
        IToolApprovalService approvals,
        AgentExecutionOptions policy,
        CancellationToken token)
    {
        string callId = Guid.NewGuid().ToString("N");
        string preview;
        try
        {
            preview = approvalPolicy.BuildPreview(arguments);
        }
        catch (Exception)
        {
            // 预览构造失败视为工具自身缺陷：不执行也不挂起，直接错误信封。
            return ToolResult.Error(
                $"Tool '{function.Name}' could not render its approval preview.",
                code: "tool_error",
                hint: "Check the arguments; if they look correct, avoid this tool for the current turn.").Content;
        }
        ToolApprovalRequest request = new(
            turn.TenantId, user.UserId, turn.ConversationId ?? string.Empty, turn.TraceId,
            function.Name, callId, preview,
            policy.ToolApprovalTimeoutSeconds > 0
                ? TimeSpan.FromSeconds(policy.ToolApprovalTimeoutSeconds)
                : Timeout.InfiniteTimeSpan);
        ToolApprovalRecord approval = await approvals.OpenAsync(request, token).ConfigureAwait(false);
        scope.TurnEvents.Writer.TryWrite(new AgentStreamEvent
        {
            Type = AgentStreamEventType.ApprovalRequested,
            ToolName = function.Name,
            ToolCallId = callId,
            ApprovalId = approval.ApprovalId,
            ApprovalExpiresAt = approval.ExpiresAt,
            Content = preview
        });
        ToolApprovalOutcome outcome = await approvals.AwaitAsync(
            approval.ApprovalId, request.Timeout, token).ConfigureAwait(false);
        scope.TurnEvents.Writer.TryWrite(new AgentStreamEvent
        {
            Type = AgentStreamEventType.ApprovalResolved,
            ToolName = function.Name,
            ToolCallId = callId,
            ApprovalId = approval.ApprovalId,
            ApprovalState = outcome.State.ToString()
        });
        if (outcome.State != ToolApprovalState.Approved)
        {
            string reason = outcome.State switch
            {
                ToolApprovalState.Denied => "The user denied this action.",
                ToolApprovalState.Timeout => "The approval request timed out before the user decided.",
                _ => "The turn was cancelled before the user decided."
            };
            return ToolResult.Error(
                reason,
                code: outcome.State == ToolApprovalState.Timeout ? "approval_timeout" : "approval_denied",
                hint: outcome.State == ToolApprovalState.Denied
                    ? "Ask the user how to proceed instead of repeating the same call."
                    : "Ask the user whether to try again.").Content;
        }
        object? result = await function.InvokeAsync(
            new AIFunctionArguments(arguments.ToDictionary(item => item.Key, item => item.Value)) { Services = services },
            token).ConfigureAwait(false);
        bool isError = result is ToolResult { IsError: true };
        string rendered = ToolResultText.Render(result) ?? string.Empty;
        await approvals.ReportExecutionAsync(turn.TenantId, approval.ApprovalId, !isError, isError ? rendered : null, token).ConfigureAwait(false);
        return rendered;
    }
}
