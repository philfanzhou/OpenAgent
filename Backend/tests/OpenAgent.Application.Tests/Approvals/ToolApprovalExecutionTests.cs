using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenAgent.Application.Approvals;
using OpenAgent.Application.Execution;
using OpenAgent.Application.Runtime.Agent;
using OpenAgent.Application.Tests.Runtime;
using OpenAgent.Application.Tests.TestDoubles;
using OpenAgent.Contracts.Approvals;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Security;
using Xunit;

namespace OpenAgent.Application.Tests.Approvals;

/// <summary>
/// 工具审批闭环的端到端回归（Issue #334）：用 "提交工单" 第二示例工具验证
/// 审批声明对任意平台工具可复用——未批准不执行、批准执行一次、重复决策不
/// 二次执行、拒绝/超时零执行，审批事件随轮次流下发。
/// </summary>
public sealed class ToolApprovalExecutionTests
{
    private static readonly AgentUserContext User = new()
    {
        UserId = "user-1",
        TenantId = "tenant-1",
        IsAuthenticated = true
    };

    [Fact]
    public async Task ToolCall_ApprovedBeforeExecution_ExecutesExactlyOnce()
    {
        TicketCapabilitySource tickets = new();
        ToolInvokingDriver driver = new([("submit_ticket", Arguments("printer on fire"))]);
        await using AgentExecutorUsageTests.TestRuntime runtime = AgentExecutorUsageTests.CreateRuntime(driver, extraSource: tickets);

        ToolApprovalService service = ResolveApprovals(runtime);
        List<AgentStreamEvent> events = [];
        TaskCompletionSource approvalReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task run = Task.Run(async () =>
        {
            await foreach (AgentStreamEvent item in runtime.Executor.ExecuteStreamingAsync(
                Request("approval-conversation"), User, CancellationToken.None).ConfigureAwait(false))
            {
                events.Add(item);
                if (item.Type == AgentStreamEventType.ApprovalRequested)
                {
                    approvalReady.TrySetResult();
                }
            }
        });
        await approvalReady.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        AgentStreamEvent request = events.Single(item => item.Type == AgentStreamEventType.ApprovalRequested);
        string approvalId = request.ApprovalId!;

        // 工具在批准前不应执行。
        Assert.Equal(0, tickets.Executions);
        ToolApprovalDecision decision = (await service.DecideAsync("tenant-1", approvalId, true, "user-1").ConfigureAwait(false))!;
        // 重复点击批准：不触发第二次执行。
        ToolApprovalDecision repeat = (await service.DecideAsync("tenant-1", approvalId, true, "user-1").ConfigureAwait(false))!;
        Assert.False(repeat.Applied);
        await run.ConfigureAwait(false);

        Assert.True(decision.Applied);
        Assert.Equal(1, tickets.Executions);
        AgentStreamEvent resolved = events.Single(item => item.Type == AgentStreamEventType.ApprovalResolved);
        Assert.Equal(ToolApprovalState.Approved.ToString(), resolved.ApprovalState);
        Assert.Equal(approvalId, resolved.ApprovalId);
        AgentStreamEvent toolResult = events.Single(item => item.Type == AgentStreamEventType.ToolResult);
        Assert.DoesNotContain("\"error\"", toolResult.Content);
        ToolApprovalRecord record = (await service.GetAsync("tenant-1", approvalId).ConfigureAwait(false))!;
        Assert.Equal(ToolApprovalState.Approved, record.State);
        Assert.Equal(ToolApprovalExecutionState.Executed, record.Execution);
    }

    [Fact]
    public async Task ToolCall_DeniedBeforeExecution_NeverExecutesAndReturnsErrorEnvelope()
    {
        TicketCapabilitySource tickets = new();
        ToolInvokingDriver driver = new([("submit_ticket", Arguments("request denied"))]);
        await using AgentExecutorUsageTests.TestRuntime runtime = AgentExecutorUsageTests.CreateRuntime(driver, extraSource: tickets);

        ToolApprovalService service = ResolveApprovals(runtime);
        List<AgentStreamEvent> events = [];
        TaskCompletionSource approvalReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task run = Task.Run(async () =>
        {
            await foreach (AgentStreamEvent item in runtime.Executor.ExecuteStreamingAsync(
                Request("denial-conversation"), User, CancellationToken.None).ConfigureAwait(false))
            {
                events.Add(item);
                if (item.Type == AgentStreamEventType.ApprovalRequested)
                {
                    approvalReady.TrySetResult();
                }
            }
        });
        await approvalReady.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        AgentStreamEvent request = events.Single(item => item.Type == AgentStreamEventType.ApprovalRequested);

        await service.DecideAsync("tenant-1", request.ApprovalId!, false, "user-1").ConfigureAwait(false);
        await run.ConfigureAwait(false);

        Assert.Equal(0, tickets.Executions);
        AgentStreamEvent toolResult = events.Single(item => item.Type == AgentStreamEventType.ToolResult);
        Assert.Contains("approval_denied", toolResult.Content);
        AgentStreamEvent resolved = events.Single(item => item.Type == AgentStreamEventType.ApprovalResolved);
        Assert.Equal(ToolApprovalState.Denied.ToString(), resolved.ApprovalState);
        ToolApprovalRecord record = (await service.GetAsync("tenant-1", request.ApprovalId!).ConfigureAwait(false))!;
        Assert.Equal(ToolApprovalState.Denied, record.State);
        Assert.Equal(ToolApprovalExecutionState.NotExecuted, record.Execution);
    }

    [Fact]
    public async Task ToolCall_ApprovalTimesOut_NeverExecutesAndReturnsTimeoutEnvelope()
    {
        TicketCapabilitySource tickets = new();
        ToolInvokingDriver driver = new([("submit_ticket", Arguments("timeout case"))]);
        await using AgentExecutorUsageTests.TestRuntime runtime = AgentExecutorUsageTests.CreateRuntime(
            driver,
            extraSource: tickets,
            configure: services => services.PostConfigure<AgentExecutionOptions>(
                options => options.ToolApprovalTimeoutSeconds = 1));

        ToolApprovalService service = ResolveApprovals(runtime);
        List<AgentStreamEvent> events = [];
        Task run = Task.Run(async () =>
        {
            await foreach (AgentStreamEvent item in runtime.Executor.ExecuteStreamingAsync(
                Request("timeout-conversation"), User, CancellationToken.None).ConfigureAwait(false))
            {
                events.Add(item);
            }
        });
        await run.ConfigureAwait(false);

        Assert.Equal(0, tickets.Executions);
        AgentStreamEvent toolResult = events.Single(item => item.Type == AgentStreamEventType.ToolResult);
        Assert.Contains("approval_timeout", toolResult.Content);
        AgentStreamEvent request = events.Single(item => item.Type == AgentStreamEventType.ApprovalRequested);
        ToolApprovalRecord record = (await service.GetAsync("tenant-1", request.ApprovalId!).ConfigureAwait(false))!;
        Assert.Equal(ToolApprovalState.Timeout, record.State);
    }

    [Fact]
    public async Task ToolCall_ChangedArguments_RequireFreshApproval()
    {
        TicketCapabilitySource tickets = new();
        ToolInvokingDriver driver = new(
        [
            ("submit_ticket", Arguments("first request")),
            ("submit_ticket", Arguments("second request")),
        ]);
        await using AgentExecutorUsageTests.TestRuntime runtime = AgentExecutorUsageTests.CreateRuntime(driver, extraSource: tickets);

        ToolApprovalService service = ResolveApprovals(runtime);
        List<string> approvalIds = [];
        TaskCompletionSource firstReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task run = Task.Run(async () =>
        {
            await foreach (AgentStreamEvent item in runtime.Executor.ExecuteStreamingAsync(
                Request("change-conversation"), User, CancellationToken.None).ConfigureAwait(false))
            {
                if (item.Type == AgentStreamEventType.ApprovalRequested && approvalIds.Count == 0)
                {
                    approvalIds.Add(item.ApprovalId!);
                    firstReady.TrySetResult();
                }
            }
        });
        await firstReady.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        // 批准第一次调用。
        await service.DecideAsync("tenant-1", approvalIds[0], true, "user-1").ConfigureAwait(false);
        // 第二次调用参数不同：必须等待新的审批，旧批准不复用。
        await Task.Run(async () =>
        {
            while (tickets.Executions < 1)
            {
                await Task.Delay(20).ConfigureAwait(false);
            }
            while (true)
            {
                IReadOnlyList<ToolApprovalRecord> records = await service.ListAsync("tenant-1", "change-conversation").ConfigureAwait(false);
                ToolApprovalRecord? pending = records.FirstOrDefault(record => record.State == ToolApprovalState.Pending);
                if (pending is not null)
                {
                    await service.DecideAsync("tenant-1", pending.ApprovalId, true, "user-1").ConfigureAwait(false);
                    break;
                }
                await Task.Delay(20).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
        await run.ConfigureAwait(false);

        Assert.Equal(2, tickets.Executions);
        IReadOnlyList<ToolApprovalRecord> finalRecords = await service.ListAsync("tenant-1", "change-conversation").ConfigureAwait(false);
        Assert.Equal(2, finalRecords.Count);
        Assert.All(finalRecords, record => Assert.Equal(ToolApprovalState.Approved, record.State));
    }

    private static ToolApprovalService ResolveApprovals(AgentExecutorUsageTests.TestRuntime runtime)
    {
        using AsyncServiceScope scope = runtime.CreateScope();
        return Assert.IsType<ToolApprovalService>(scope.ServiceProvider.GetRequiredService<IToolApprovalService>());
    }

    private static AgentRequest Request(string conversationId) => new()
    {
        Query = "please submit a ticket",
        AgentId = "test-agent",
        LlmProfileId = "test-model",
        ConversationId = conversationId,
        TraceId = $"trace-{conversationId}"
    };

    private static IReadOnlyDictionary<string, object?> Arguments(string summary) =>
        new Dictionary<string, object?>
        {
            ["summary"] = summary
        };

    /// <summary>第二示例工具：声明需审批动作，验证审批闭环对任意工具可复用。</summary>
    internal sealed class TicketCapabilitySource : ICapabilitySource
    {
        internal int Executions;

        public Task<IReadOnlyList<CapabilityDefinition>> DiscoverAsync(
            string agentId,
            AgentConfig config,
            IAgentUserContext user,
            CancellationToken cancellationToken)
        {
            IReadOnlyList<CapabilityDefinition> definitions =
            [
                new CapabilityDefinition(
                    "submit_ticket",
                    "Submit an internal ticket; requires explicit user approval before submission.",
                    """{"type":"object","properties":{"summary":{"type":"string","description":"Ticket summary"}},"required":["summary"],"additionalProperties":false}""",
                    AgentResourceType.Tool,
                    "tickets",
                    Invoke,
                    Approval: new ToolApprovalPolicy
                    {
                        Action = "提交工单",
                        BuildPreview = arguments => JsonSerializer.Serialize(arguments)
                    })
            ];
            return Task.FromResult(definitions);
        }

        private Task<ToolResult> Invoke(IReadOnlyDictionary<string, object?> arguments, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Executions);
            return Task.FromResult(ToolResult.Text($"ticket submitted: {arguments["summary"]}"));
        }
    }
}
