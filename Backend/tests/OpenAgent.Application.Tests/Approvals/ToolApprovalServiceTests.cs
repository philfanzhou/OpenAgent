using Moq;
using OpenAgent.Application.Approvals;
using OpenAgent.Contracts.Approvals;
using Xunit;

namespace OpenAgent.Application.Tests.Approvals;

public sealed class ToolApprovalServiceTests
{
    private static ToolApprovalRequest Request(
        string toolName = "send_email",
        TimeSpan? timeout = null,
        string tenantId = "tenant-1",
        string userId = "user-1") => new(
        tenantId, userId, "conversation-1", "trace-1", toolName, "call-1",
        """{"to":["a@example.com"],"subject":"hi"}""",
        timeout ?? TimeSpan.FromMinutes(5));

    [Theory]
    [InlineData(true, ToolApprovalState.Approved)]
    [InlineData(false, ToolApprovalState.Denied)]
    public async Task AwaitAsync_ObservesEarlyDecisionExactlyOnce(bool approved, ToolApprovalState expected)
    {
        ToolApprovalService service = new();
        ToolApprovalRecord record = await service.OpenAsync(Request());
        await service.DecideAsync("tenant-1", record.ApprovalId, approved, "user-1");

        ToolApprovalOutcome outcome = await service.AwaitAsync(record.ApprovalId, TimeSpan.FromSeconds(1));

        Assert.Equal(expected, outcome.State);
        Assert.Equal(expected, outcome.Record.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.AwaitAsync(record.ApprovalId, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task DecideAsync_LostUpdate_UsesCommittedDecisionForWaiter()
    {
        var store = new Mock<IToolApprovalStore>();
        store.Setup(s => s.CreateAsync(It.IsAny<ToolApprovalRecord>(), default))
            .ReturnsAsync((ToolApprovalRecord row, CancellationToken _) => row);
        ToolApprovalService service = new(store.Object);
        ToolApprovalRecord record = await service.OpenAsync(Request());
        store.Setup(s => s.GetAsync("tenant-1", record.ApprovalId, default))
            .ReturnsAsync(record with { State = ToolApprovalState.Denied });
        Task<ToolApprovalOutcome> waiting = service.AwaitAsync(record.ApprovalId, TimeSpan.FromSeconds(1));

        var result = await service.DecideAsync("tenant-1", record.ApprovalId, true, "user-1");

        Assert.False(result!.Applied);
        Assert.Equal(ToolApprovalState.Denied, result.Approval.State);
        Assert.Equal(ToolApprovalState.Denied, (await waiting).State);
    }

    [Fact]
    public async Task DecideAsync_Approve_ReleasesWaiterWithApproved()
    {
        ToolApprovalService service = new();
        ToolApprovalRecord record = await service.OpenAsync(Request());
        Task<ToolApprovalOutcome> waiting = service.AwaitAsync(record.ApprovalId, TimeSpan.FromSeconds(30));

        ToolApprovalDecision decision = (await service.DecideAsync("tenant-1", record.ApprovalId, true, "user-1"))!;
        ToolApprovalOutcome outcome = await waiting;

        Assert.True(decision.Applied);
        Assert.Equal(ToolApprovalState.Approved, decision.Approval.State);
        Assert.Equal("user-1", decision.Approval.DecidedBy);
        Assert.Equal(ToolApprovalState.Approved, outcome.State);
        Assert.Equal(ToolApprovalState.Approved, (await service.GetAsync("tenant-1", record.ApprovalId))!.State);
    }

    [Fact]
    public async Task DecideAsync_DuplicateDecision_ReturnsCurrentStateWithoutSecondTransition()
    {
        ToolApprovalService service = new();
        ToolApprovalRecord record = await service.OpenAsync(Request());
        await service.DecideAsync("tenant-1", record.ApprovalId, true, "user-1");

        // 重复点击批准：不再迁移状态，也不允许随后反悔为拒绝。
        ToolApprovalDecision repeat = (await service.DecideAsync("tenant-1", record.ApprovalId, true, "user-1"))!;
        ToolApprovalDecision lateDeny = (await service.DecideAsync("tenant-1", record.ApprovalId, false, "user-1"))!;

        Assert.False(repeat.Applied);
        Assert.False(lateDeny.Applied);
        Assert.Equal(ToolApprovalState.Approved, lateDeny.Approval.State);
    }

    [Fact]
    public async Task DecideAsync_ConcurrentDecisions_OnlyOneTransitions()
    {
        ToolApprovalService service = new();
        ToolApprovalRecord record = await service.OpenAsync(Request());
        Task<ToolApprovalDecision?>[] decisions =
        [
            service.DecideAsync("tenant-1", record.ApprovalId, true, "user-1"),
            service.DecideAsync("tenant-1", record.ApprovalId, true, "user-1"),
            service.DecideAsync("tenant-1", record.ApprovalId, false, "user-1"),
        ];
        ToolApprovalDecision?[] results = await Task.WhenAll(decisions);

        Assert.Single(results.Where(decision => decision!.Applied));
        ToolApprovalState state = results.Select(decision => decision!.Approval.State).Distinct().Single();
        Assert.Contains(
            [ToolApprovalState.Approved, ToolApprovalState.Denied],
            candidate => candidate == state);
    }

    [Fact]
    public async Task AwaitAsync_Timeout_ConvergesToTimeoutState()
    {
        ToolApprovalService service = new();
        ToolApprovalRecord record = await service.OpenAsync(Request(timeout: TimeSpan.FromMilliseconds(50)));

        ToolApprovalOutcome outcome = await service.AwaitAsync(record.ApprovalId, TimeSpan.FromMilliseconds(50));

        Assert.Equal(ToolApprovalState.Timeout, outcome.State);
        Assert.Equal("system:timeout", outcome.Record.DecidedBy);
        // 超时后用户迟到批准不再生效。
        ToolApprovalDecision late = (await service.DecideAsync("tenant-1", record.ApprovalId, true, "user-1"))!;
        Assert.False(late.Applied);
    }

    [Fact]
    public async Task AwaitAsync_TurnCancellation_ConvergesToCancelled()
    {
        ToolApprovalService service = new();
        ToolApprovalRecord record = await service.OpenAsync(Request());
        using CancellationTokenSource cancelled = new();

        Task<ToolApprovalOutcome> waiting = service.AwaitAsync(record.ApprovalId, TimeSpan.FromSeconds(30), cancelled.Token);
        await Task.Yield();
        cancelled.Cancel();
        ToolApprovalOutcome outcome = await waiting;

        Assert.Equal(ToolApprovalState.Cancelled, outcome.State);
        Assert.Equal("system:turn-cancelled", outcome.Record.DecidedBy);
    }

    [Fact]
    public async Task ReportExecutionAsync_RecordsExecutionOutcome()
    {
        ToolApprovalService service = new();
        ToolApprovalRecord record = await service.OpenAsync(Request());
        Task<ToolApprovalOutcome> waiting = service.AwaitAsync(record.ApprovalId, TimeSpan.FromSeconds(30));
        await service.DecideAsync("tenant-1", record.ApprovalId, true, "user-1");
        await waiting;

        await service.ReportExecutionAsync("tenant-1", record.ApprovalId, succeeded: false, error: "smtp rejected");

        ToolApprovalRecord updated = (await service.GetAsync("tenant-1", record.ApprovalId))!;
        Assert.Equal(ToolApprovalExecutionState.Failed, updated.Execution);
        Assert.Equal("smtp rejected", updated.ExecutionError);
    }

    [Fact]
    public async Task DecideAsync_UnknownOrCrossTenantApproval_ReturnsNull()
    {
        ToolApprovalService service = new();
        ToolApprovalRecord record = await service.OpenAsync(Request());

        Assert.Null(await service.DecideAsync("tenant-1", "missing", true, "user-1"));
        Assert.Null(await service.DecideAsync("tenant-2", record.ApprovalId, true, "user-2"));
        Assert.Null(await service.GetAsync("tenant-2", record.ApprovalId));
    }

    [Fact]
    public async Task ListAsync_ReturnsConversationApprovalsOnly()
    {
        ToolApprovalService service = new();
        ToolApprovalRecord inConversation = await service.OpenAsync(Request());
        ToolApprovalRecord otherConversation = await service.OpenAsync(
            Request(timeout: null, tenantId: "tenant-1") with { ConversationId = "conversation-2" });

        IReadOnlyList<ToolApprovalRecord> records = await service.ListAsync("tenant-1", "conversation-1");

        Assert.Contains(records, record => record.ApprovalId == inConversation.ApprovalId);
        Assert.DoesNotContain(records, record => record.ApprovalId == otherConversation.ApprovalId);
    }

    [Fact]
    public async Task SweepInterruptedAsync_MarksPendingAsTimeoutWithoutExecuting()
    {
        ToolApprovalService service = new();
        await service.OpenAsync(Request());
        await service.OpenAsync(Request());

        int swept = await service.SweepInterruptedAsync();

        Assert.Equal(2, swept);
        IReadOnlyList<ToolApprovalRecord> records = await service.ListAsync("tenant-1", "conversation-1");
        Assert.All(records, record =>
        {
            Assert.Equal(ToolApprovalState.Timeout, record.State);
            Assert.Equal("system:restart", record.DecidedBy);
        });
    }
}
