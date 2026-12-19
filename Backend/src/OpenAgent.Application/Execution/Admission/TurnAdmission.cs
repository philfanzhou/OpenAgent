using System.Diagnostics;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;

namespace OpenAgent.Application.Execution.Admission;

/// <summary>
/// FIFO among eligible tenants; a saturated tenant cannot block other tenants.
/// 内存高压（#349，注入 <see cref="IMemoryLoadSource"/> 时启用）：即使有空闲名额，新轮次也先
/// 进入排队等待（不拒绝、不终止在跑轮次），采样确认压力解除后由清扫任务自动放行。
/// </summary>
internal sealed class TurnAdmission : IDisposable
{
    private readonly AdmissionOptions _limits;
    private readonly IMemoryLoadSource? _memory;
    private readonly object _gate = new();
    private readonly LinkedList<AdmissionTicket> _waiting = new();
    private readonly Dictionary<string, int> _activeTenants = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _pressureSweep;
    private readonly Dictionary<(string, string), int> _accounts = new();
    private int _active;

    public TurnAdmission(IOptions<AdmissionOptions> options, IMemoryLoadSource? memory = null)
    {
        _limits = options.Value;
        _memory = memory;
        _pressureSweep = memory is null ? Task.CompletedTask : SweepPressureReliefAsync();
    }

    internal AdmissionTicket Enter(string tenant, CancellationToken ct, string user = "")
    {
        ct.ThrowIfCancellationRequested();
        AdmissionTicket ticket = new(this, tenant, user);
        // 文件采样在锁外执行；压力只影响"是否立即执行"，不改变排队/拒绝语义。
        bool pressure = _memory is not null && _memory.IsUnderPressure();
        lock (_gate)
        {
            // 压力解除后，下一次清扫前到达的请求也必须让已有合资格等待者先执行。
            if (!pressure && _waiting.Count > 0)
            {
                StartEligibleLocked();
            }
            if (!pressure && _active < _limits.MaxConcurrentTurns && Eligible(ticket))
            {
                Start(ticket);
            }
            else
            {
                if (_waiting.Count >= _limits.MaxQueuedTurns
                    || _waiting.Count(item => item.Tenant == tenant) >= _limits.MaxQueuedPerTenant
                    || _waiting.Count(item => item.Account == ticket.Account) >= _limits.MaxQueuedPerUser)
                {
                    AdmissionMetrics.Rejected.Add(1);
                    throw new RuntimeAdmissionException(AgentErrorCode.RuntimeQueueFull,
                        "Runtime capacity is busy. Retry after the indicated delay.", _limits.RetryAfterSeconds);
                }
                ticket.Node = _waiting.AddLast(ticket);
                ticket.WasQueued = true;
                AdmissionMetrics.Waiting.Add(1);
            }
        }
        // Cancellation may run synchronously. Register outside the scheduler lock.
        ticket.Arm(ct, TimeSpan.FromSeconds(_limits.QueueTimeoutSeconds));
        return ticket;
    }

    internal TurnAdmissionLoad GetLoad()
    {
        bool pressure = _memory?.IsUnderPressure() == true;
        lock (_gate) return new(_active, _waiting.Count, _limits.MaxConcurrentTurns, pressure);
    }

    private bool Eligible(AdmissionTicket ticket) =>
        ActiveFor(ticket.Tenant) < _limits.MaxConcurrentPerTenant
        && _accounts.GetValueOrDefault(ticket.Account) < _limits.MaxConcurrentPerUser;

    private int ActiveFor(string tenant) => _activeTenants.GetValueOrDefault(tenant);

    private void Start(AdmissionTicket ticket)
    {
        ticket.StartedAt = Stopwatch.GetTimestamp();
        _active++;
        _accounts[ticket.Account] = _accounts.GetValueOrDefault(ticket.Account) + 1;
        _activeTenants[ticket.Tenant] = ActiveFor(ticket.Tenant) + 1;
        AdmissionMetrics.Active.Add(1);
        AdmissionMetrics.QueueTime.Record(Stopwatch.GetElapsedTime(ticket.EnqueuedAt).TotalSeconds);
        ticket.Ready.TrySetResult();
    }

    internal void CancelWaiting(AdmissionTicket ticket, CancellationToken ct)
    {
        lock (_gate)
        {
            if (ticket.StartedAt == 0) End(ticket, ct: ct);
        }
    }

    internal void End(AdmissionTicket ticket, bool timeout = false, CancellationToken ct = default)
    {
        // 采样在锁外执行；高压期间不放行新的等待者，在跑轮次照常收尾并归还容量。
        bool pressure = _memory is not null && _memory.IsUnderPressure();
        lock (_gate)
        {
            if (ticket.Ended)
            {
                return;
            }
            // Queue deadlines only govern waiting, never an already admitted execution.
            if (timeout && ticket.StartedAt != 0)
            {
                return;
            }
            ticket.Ended = true;
            if (ticket.Node is { } node)
            {
                _waiting.Remove(node);
                ticket.Node = null;
                AdmissionMetrics.Waiting.Add(-1);
                AdmissionMetrics.QueueTime.Record(Stopwatch.GetElapsedTime(ticket.EnqueuedAt).TotalSeconds);
                if (timeout)
                {
                    ticket.Ready.TrySetException(new RuntimeAdmissionException(AgentErrorCode.RuntimeQueueTimeout,
                        "Runtime queue wait timed out. Retry after the indicated delay.", _limits.RetryAfterSeconds));
                }
                else
                {
                    ticket.Ready.TrySetCanceled(ct.IsCancellationRequested ? ct : new CancellationToken(true));
                }
            }
            else if (ticket.StartedAt != 0)
            {
                _active--;
                if (--_accounts[ticket.Account] == 0) _accounts.Remove(ticket.Account);
                int count = ActiveFor(ticket.Tenant) - 1;
                if (count == 0) _activeTenants.Remove(ticket.Tenant);
                else _activeTenants[ticket.Tenant] = count;
                AdmissionMetrics.Active.Add(-1);
                AdmissionMetrics.ExecutionTime.Record(Stopwatch.GetElapsedTime(ticket.StartedAt).TotalSeconds);
            }
            if (!pressure)
            {
                StartEligibleLocked();
            }
        }
    }

    /// <summary>按 FIFO 放行等待中的可执行轮次（容量与租户配额允许时）。</summary>
    private void StartEligibleLocked()
    {
        LinkedListNode<AdmissionTicket>? next = _waiting.First;
        while (_active < _limits.MaxConcurrentTurns && next is not null)
        {
            LinkedListNode<AdmissionTicket> current = next;
            next = next.Next;
            if (!Eligible(current.Value))
            {
                continue;
            }
            _waiting.Remove(current);
            current.Value.Node = null;
            AdmissionMetrics.Waiting.Add(-1);
            Start(current.Value);
        }
    }

    /// <summary>
    /// 内存压力放行清扫：因压力排队的轮次没有任何执行事件可触发解除，按采样间隔轮询，
    /// 压力解除即放行全部可执行等待者。已获准执行的轮次不受影响。
    /// </summary>
    private async Task SweepPressureReliefAsync()
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(Math.Clamp(_limits.MemoryPressureSamplingSeconds, 1, 5)));
        try
        {
            while (await timer.WaitForNextTickAsync(_stopping.Token).ConfigureAwait(false))
            {
                if (_memory is null || _memory.IsUnderPressure())
                {
                    continue;
                }
                lock (_gate)
                {
                    if (_waiting.Count > 0)
                    {
                        StartEligibleLocked();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        _stopping.Cancel();
        try
        {
            _pressureSweep.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException) { }
        _stopping.Dispose();
    }
}
