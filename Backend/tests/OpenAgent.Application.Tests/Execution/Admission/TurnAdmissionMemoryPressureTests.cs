using Microsoft.Extensions.Options;
using OpenAgent.Application.Execution.Admission;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;
using Xunit;

namespace OpenAgent.Application.Tests.Execution.Admission;

/// <summary>
/// #349 内存压力准入：高压时新轮次排队而非执行（不拒绝、不终止在跑轮次），
/// 压力解除后由清扫自动放行；排队超时语义不变。
/// </summary>
public sealed class TurnAdmissionMemoryPressureTests
{
    private sealed class FakeMemoryLoadSource : IMemoryLoadSource
    {
        private readonly object _gate = new();
        private bool _pressure;
        public bool IsUnderPressure() { lock (_gate) { return _pressure; } }
        public void Set(bool pressure) { lock (_gate) { _pressure = pressure; } }
    }

    private static TurnAdmission Create(IMemoryLoadSource memory, int samplingSeconds = 1, int queueTimeout = 30) =>
        new(Options.Create(new AdmissionOptions
        {
            MaxConcurrentTurns = 2,
            MaxConcurrentPerTenant = 2,
            MaxQueuedTurns = 8,
            MaxQueuedPerTenant = 8,
            QueueTimeoutSeconds = queueTimeout,
            MemoryPressureSamplingSeconds = samplingSeconds,
        }), memory);

    [Fact]
    public void Enter_AfterPressureRelief_SkipsSaturatedAccountButRespectsEarlierEligiblePeers()
    {
        FakeMemoryLoadSource memory = new();
        using TurnAdmission admission = new(Options.Create(new AdmissionOptions
        {
            MaxConcurrentTurns = 2,
            MaxConcurrentPerTenant = 2,
            MaxConcurrentPerUser = 1,
            MemoryPressureSamplingSeconds = 5
        }), memory);
        using AdmissionTicket active = admission.Enter("tenant", default, "one");
        memory.Set(true);
        using AdmissionTicket blocked = admission.Enter("tenant", default, "one");
        using AdmissionTicket eligible = admission.Enter("tenant", default, "two");
        memory.Set(false);
        using AdmissionTicket newcomer = admission.Enter("tenant", default, "three");

        Assert.False(blocked.Ready.Task.IsCompleted);
        Assert.True(eligible.Ready.Task.IsCompletedSuccessfully);
        Assert.False(newcomer.Ready.Task.IsCompleted);
        active.Dispose();
        Assert.True(blocked.Ready.Task.IsCompletedSuccessfully);
        Assert.False(newcomer.Ready.Task.IsCompleted);
    }

    [Fact]
    public void Enter_AfterPressureRelief_AdmitsExistingQueueBeforeNewArrival()
    {
        FakeMemoryLoadSource memory = new();
        memory.Set(true);
        using TurnAdmission admission = Create(memory, samplingSeconds: 5);
        using AdmissionTicket first = admission.Enter("a", default);
        using AdmissionTicket second = admission.Enter("b", default);
        Assert.Equal(new TurnAdmissionLoad(0, 2, 2, UnderPressure: true), admission.GetLoad());

        memory.Set(false);
        using AdmissionTicket newcomer = admission.Enter("c", default);
        Assert.True(first.Ready.Task.IsCompletedSuccessfully);
        Assert.True(second.Ready.Task.IsCompletedSuccessfully);
        Assert.False(newcomer.Ready.Task.IsCompleted);
        Assert.Equal(new TurnAdmissionLoad(2, 1, 2), admission.GetLoad());

        first.Dispose();
        Assert.True(newcomer.Ready.Task.IsCompletedSuccessfully);
        Assert.Equal(new TurnAdmissionLoad(2, 0, 2), admission.GetLoad());
    }

    [Fact]
    public void Enter_UnderPressure_QueuesInsteadOfRunningDespiteFreeCapacity()
    {
        FakeMemoryLoadSource memory = new();
        memory.Set(true);
        using TurnAdmission admission = Create(memory);

        using AdmissionTicket ticket = admission.Enter("a", default);

        Assert.True(ticket.WasQueued);
        Assert.False(ticket.Ready.Task.IsCompleted);
    }

    [Fact]
    public async Task Enter_PressureRelieved_SweepAdmitsWaitingTurn()
    {
        FakeMemoryLoadSource memory = new();
        memory.Set(true);
        using TurnAdmission admission = Create(memory);

        using AdmissionTicket ticket = admission.Enter("a", default);
        Assert.True(ticket.WasQueued);
        memory.Set(false);
        await ticket.Ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Enter_ActiveTurn_NotAffectedByPressureAndReleasesCapacity()
    {
        FakeMemoryLoadSource memory = new();
        using TurnAdmission admission = Create(memory);
        using AdmissionTicket active = admission.Enter("a", default);
        await active.Ready.Task;

        memory.Set(true);
        using AdmissionTicket waiting = admission.Enter("a", default);
        Assert.True(waiting.WasQueued);

        // 在跑轮次照常收尾；高压期间归还的容量不放行等待者。
        active.Dispose();
        Assert.False(waiting.Ready.Task.IsCompleted);

        memory.Set(false);
        await waiting.Ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Enter_UnderPressure_LongWaitStillHitsQueueTimeout()
    {
        FakeMemoryLoadSource memory = new();
        memory.Set(true);
        using TurnAdmission admission = Create(memory, queueTimeout: 1);

        using AdmissionTicket expired = admission.Enter("a", default);
        RuntimeAdmissionException error =
            await Assert.ThrowsAsync<RuntimeAdmissionException>(() => expired.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(AgentErrorCode.RuntimeQueueTimeout, error.ErrorCode);
    }
}
