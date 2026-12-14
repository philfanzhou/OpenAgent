using System.Collections.Concurrent;
using OpenAgent.Contracts.Approvals;

namespace OpenAgent.Application.Approvals;

/// <summary>数据库决定终态。进程内信号仅用于唤醒发起本轮的等待者。</summary>
public sealed class ToolApprovalService(IToolApprovalStore? store = null) : IToolApprovalService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    private readonly ConcurrentDictionary<string, Waiter> _pending = new(StringComparer.Ordinal);
    // 仅无持久层的测试装配保留历史。
    private readonly ConcurrentDictionary<string, ToolApprovalRecord> _memory = new(StringComparer.Ordinal);

    private sealed record Waiter(string TenantId)
    {
        internal int Claimed;
        internal TaskCompletionSource<ToolApprovalRecord> Decision { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public async Task<ToolApprovalRecord> OpenAsync(ToolApprovalRequest request, CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ToolApprovalRecord record = new()
        {
            ApprovalId = Guid.NewGuid().ToString("N"),
            TenantId = request.TenantId,
            UserId = request.UserId,
            ConversationId = request.ConversationId,
            TurnId = request.TurnId,
            ToolName = request.ToolName,
            CallId = request.CallId,
            PreviewJson = request.PreviewJson,
            State = ToolApprovalState.Pending,
            Execution = ToolApprovalExecutionState.NotExecuted,
            CreatedAt = now,
            ExpiresAt = request.Timeout > TimeSpan.Zero ? now + request.Timeout : DateTimeOffset.MaxValue
        };
        if (store != null)
            record = await store.CreateAsync(record, cancellationToken).ConfigureAwait(false);
        else
            _memory[record.ApprovalId] = record;
        _pending[record.ApprovalId] = new Waiter(record.TenantId);
        return record;
    }

    public async Task<ToolApprovalOutcome> AwaitAsync(string approvalId, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!_pending.TryGetValue(approvalId, out Waiter? waiter) || Interlocked.Exchange(ref waiter.Claimed, 1) != 0)
            throw new InvalidOperationException($"Unknown or already claimed approval '{approvalId}'.");

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout > TimeSpan.Zero) deadline.CancelAfter(timeout);
        ToolApprovalRecord record;
        try
        {
            while (true)
            {
                try
                {
                    record = await waiter.Decision.Task.WaitAsync(
                        store == null ? Timeout.InfiniteTimeSpan : PollInterval, deadline.Token).ConfigureAwait(false);
                    break;
                }
                catch (TimeoutException)
                {
                    // 决策可能由其他 Engine 提交，不依赖进程亲和。
                    record = await GetAsync(waiter.TenantId, approvalId, deadline.Token).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("Pending approval no longer exists.");
                    if (record.State != ToolApprovalState.Pending) break;
                }
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            bool cancelled = cancellationToken.IsCancellationRequested;
            ToolApprovalDecision? decision = await TransitionAsync(waiter.TenantId, approvalId,
                cancelled ? ToolApprovalState.Cancelled : ToolApprovalState.Timeout,
                cancelled ? "system:turn-cancelled" : "system:timeout", CancellationToken.None).ConfigureAwait(false);
            record = decision?.Approval ?? throw new InvalidOperationException("Missing approval decision.");
        }
        finally
        {
            _pending.TryRemove(approvalId, out _);
        }
        return new(record.State, record);
    }

    public async Task ReportExecutionAsync(string tenantId, string approvalId, bool succeeded, string? error, CancellationToken cancellationToken = default)
    {
        ToolApprovalExecutionState execution = succeeded ? ToolApprovalExecutionState.Executed : ToolApprovalExecutionState.Failed;
        if (store != null)
            await store.MarkExecutionAsync(tenantId, approvalId, execution, error, cancellationToken).ConfigureAwait(false);
        else if (_memory.TryGetValue(approvalId, out var record) && record.TenantId == tenantId && record.State == ToolApprovalState.Approved)
            _memory.TryUpdate(approvalId, record with { Execution = execution, ExecutionError = error }, record);
    }

    public Task<ToolApprovalDecision?> DecideAsync(string tenantId, string approvalId, bool approved, string decidedBy, CancellationToken cancellationToken = default) =>
        TransitionAsync(tenantId, approvalId, approved ? ToolApprovalState.Approved : ToolApprovalState.Denied, decidedBy, cancellationToken);

    private async Task<ToolApprovalDecision?> TransitionAsync(string tenantId, string id, ToolApprovalState target, string actor, CancellationToken ct)
    {
        ToolApprovalRecord? saved = null;
        if (store != null)
        {
            saved = await store.TransitionAsync(tenantId, id, ToolApprovalState.Pending, target, actor, ct).ConfigureAwait(false);
        }
        else if (_memory.TryGetValue(id, out var original) && original.TenantId == tenantId
            && original.State == ToolApprovalState.Pending
            && (target == ToolApprovalState.Timeout || original.ExpiresAt > DateTimeOffset.UtcNow))
        {
            var updated = original with { State = target, DecidedBy = actor, DecidedAt = DateTimeOffset.UtcNow };
            if (_memory.TryUpdate(id, updated, original)) saved = updated;
        }

        // 条件更新未命中时只采纳已落库的终态，绝不以本地请求释放等待者。
        ToolApprovalRecord? actual = saved ?? await ReadAsync(tenantId, id, ct).ConfigureAwait(false);
        if (actual == null) return null;
        if (actual.State == ToolApprovalState.Pending)
        {
            if (target == ToolApprovalState.Timeout || actual.ExpiresAt > DateTimeOffset.UtcNow)
                throw new InvalidOperationException("Approval decision could not be persisted.");
            var expired = await TransitionAsync(tenantId, id, ToolApprovalState.Timeout, "system:timeout", ct).ConfigureAwait(false);
            return expired is null ? null : new(expired.Approval, false);
        }
        if (_pending.TryGetValue(id, out var waiter)) waiter.Decision.TrySetResult(actual);
        return new(actual, saved != null);
    }

    private Task<ToolApprovalRecord?> ReadAsync(string tenantId, string id, CancellationToken ct) =>
        store != null ? store.GetAsync(tenantId, id, ct)
            : Task.FromResult(_memory.TryGetValue(id, out var record) && record.TenantId == tenantId ? record : null);

    public async Task<ToolApprovalRecord?> GetAsync(string tenantId, string approvalId, CancellationToken cancellationToken = default)
    {
        var record = await ReadAsync(tenantId, approvalId, cancellationToken).ConfigureAwait(false);
        if (record is { State: ToolApprovalState.Pending } && record.ExpiresAt <= DateTimeOffset.UtcNow)
            return (await TransitionAsync(tenantId, approvalId, ToolApprovalState.Timeout, "system:timeout", cancellationToken).ConfigureAwait(false))?.Approval;
        return record;
    }

    public async Task<IReadOnlyList<ToolApprovalRecord>> ListAsync(string tenantId, string conversationId, CancellationToken cancellationToken = default)
    {
        var records = store != null
            ? await store.ListAsync(tenantId, conversationId, cancellationToken).ConfigureAwait(false)
            : _memory.Values.Where(r => r.TenantId == tenantId && r.ConversationId == conversationId)
                .OrderByDescending(r => r.CreatedAt).ToArray();
        var results = new List<ToolApprovalRecord>(records.Count);
        foreach (var record in records)
        {
            results.Add(record.State == ToolApprovalState.Pending && record.ExpiresAt <= DateTimeOffset.UtcNow
                ? await GetAsync(tenantId, record.ApprovalId, cancellationToken).ConfigureAwait(false) ?? record
                : record);
        }
        return results;
    }

    public async Task<int> SweepInterruptedAsync(CancellationToken cancellationToken = default)
    {
        if (store != null) return await store.MarkInterruptedAsync(cancellationToken).ConfigureAwait(false);
        int count = 0;
        foreach (var (id, waiter) in _pending)
        {
            if ((await TransitionAsync(waiter.TenantId, id, ToolApprovalState.Timeout, "system:restart", cancellationToken)
                .ConfigureAwait(false))?.Applied == true) count++;
        }
        return count;
    }
}
