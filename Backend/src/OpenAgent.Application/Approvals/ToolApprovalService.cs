using System.Collections.Concurrent;
using OpenAgent.Contracts.Approvals;

namespace OpenAgent.Application.Approvals;

/// <summary>
/// 审批状态机协调服务（单实例）：
/// - 执行侧 OpenAsync 创建 Pending 并注册进程内等待，AwaitAsync 挂起直到决策/超时/取消；
/// - 决策侧 DecideAsync 经原子迁移（进程内锁 + 持久层 UPDATE WHERE Pending）落定，
///   重复决策返回 Applied=false，不会触发二次执行；
/// - 无 IToolApprovalStore 时退化为纯进程内状态机（测试装配）。
/// </summary>
public sealed class ToolApprovalService(IToolApprovalStore? store = null) : IToolApprovalService
{
    private readonly ConcurrentDictionary<string, PendingApproval> _pending = new(StringComparer.Ordinal);
    // 仅在无持久化实现时保留终态快照，供 Get/List 使用；有 store 时记录从 store 读取，
    // 避免生产进程无界增长。
    private readonly ConcurrentDictionary<string, ToolApprovalRecord>? _archive
        = store is null ? new(StringComparer.Ordinal) : null;

    public async Task<ToolApprovalRecord> OpenAsync(ToolApprovalRequest request, CancellationToken cancellationToken = default)
    {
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
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow + request.Timeout
        };
        if (store != null)
        {
            record = await store.CreateAsync(record, cancellationToken).ConfigureAwait(false);
        }
        _archive?.TryAdd(record.ApprovalId, record);
        _pending[record.ApprovalId] = new PendingApproval(record);
        return record;
    }

    public async Task<ToolApprovalOutcome> AwaitAsync(string approvalId, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        PendingApproval approval = Resolve(approvalId);
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout > TimeSpan.Zero)
        {
            deadline.CancelAfter(timeout);
        }
        ToolApprovalState state;
        try
        {
            state = await approval.Decision.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            state = await FinalizeAsync(approval, ToolApprovalState.Cancelled, "system:turn-cancelled").ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            state = await FinalizeAsync(approval, ToolApprovalState.Timeout, "system:timeout").ConfigureAwait(false);
        }
        return new ToolApprovalOutcome(state, approval.Snapshot());
    }

    public async Task ReportExecutionAsync(string tenantId, string approvalId, bool succeeded, string? error, CancellationToken cancellationToken = default)
    {
        ToolApprovalExecutionState execution = succeeded
            ? ToolApprovalExecutionState.Executed
            : ToolApprovalExecutionState.Failed;
        if (store != null)
        {
            await store.MarkExecutionAsync(tenantId, approvalId, execution, error, cancellationToken).ConfigureAwait(false);
        }
        if (_pending.TryGetValue(approvalId, out PendingApproval? approval))
        {
            approval.RecordExecution(execution, error);
        }
        else if (_archive is not null && _archive.TryGetValue(approvalId, out ToolApprovalRecord? archived))
        {
            _archive[approvalId] = archived with { Execution = execution, ExecutionError = error };
        }
    }

    public async Task<ToolApprovalDecision?> DecideAsync(string tenantId, string approvalId, bool approved, string decidedBy, CancellationToken cancellationToken = default)
    {
        PendingApproval? live = _pending.GetValueOrDefault(approvalId);
        if (live is not null && !string.Equals(live.Snapshot().TenantId, tenantId, StringComparison.Ordinal))
        {
            return null;
        }
        if (live is null)
        {
            // 进程内无等待（已收敛或重启后的残留）：无存储时查归档快照，有存储时走原子迁移。
            if (store == null)
            {
                if (_archive is null
                    || !_archive.TryGetValue(approvalId, out ToolApprovalRecord? archived)
                    || !string.Equals(archived.TenantId, tenantId, StringComparison.Ordinal))
                {
                    return null;
                }
                if (archived.State != ToolApprovalState.Pending)
                {
                    return new ToolApprovalDecision(archived, false);
                }
                return new ToolApprovalDecision(
                    (await FinalizeArchiveAsync(archived, approved, decidedBy).ConfigureAwait(false))!, true);
            }
            ToolApprovalRecord? current = await store.GetAsync(tenantId, approvalId, cancellationToken).ConfigureAwait(false);
            if (current is null)
            {
                return null;
            }
            if (current.State != ToolApprovalState.Pending)
            {
                return new ToolApprovalDecision(current, false);
            }
            ToolApprovalRecord? persisted = await store.TransitionAsync(
                tenantId, approvalId, ToolApprovalState.Pending,
                approved ? ToolApprovalState.Approved : ToolApprovalState.Denied,
                decidedBy, cancellationToken).ConfigureAwait(false);
            return persisted is null
                ? new ToolApprovalDecision(await store.GetAsync(tenantId, approvalId, cancellationToken).ConfigureAwait(false)
                    ?? current, false)
                : new ToolApprovalDecision(persisted, true);
        }

        ToolApprovalState state = await FinalizeAsync(live, approved ? ToolApprovalState.Approved : ToolApprovalState.Denied, decidedBy).ConfigureAwait(false);
        return new ToolApprovalDecision(live.Snapshot(), state is ToolApprovalState.Approved or ToolApprovalState.Denied);
    }

    public async Task<ToolApprovalRecord?> GetAsync(string tenantId, string approvalId, CancellationToken cancellationToken = default)
    {
        if (_pending.TryGetValue(approvalId, out PendingApproval? live))
        {
            ToolApprovalRecord snapshot = live.Snapshot();
            if (!string.Equals(snapshot.TenantId, tenantId, StringComparison.Ordinal))
            {
                return null;
            }
            return await ExpireIfDueAsync(live).ConfigureAwait(false) ?? snapshot;
        }
        if (store != null)
        {
            return await store.GetAsync(tenantId, approvalId, cancellationToken).ConfigureAwait(false);
        }
        return _archive?.TryGetValue(approvalId, out ToolApprovalRecord? archived) == true
            && string.Equals(archived.TenantId, tenantId, StringComparison.Ordinal)
            ? archived
            : null;
    }

    public Task<IReadOnlyList<ToolApprovalRecord>> ListAsync(string tenantId, string conversationId, CancellationToken cancellationToken = default)
    {
        if (store != null)
        {
            return store.ListAsync(tenantId, conversationId, cancellationToken);
        }
        IReadOnlyList<ToolApprovalRecord> records = (_archive?.Values ?? [])
            .Where(record => string.Equals(record.TenantId, tenantId, StringComparison.Ordinal)
                && string.Equals(record.ConversationId, conversationId, StringComparison.Ordinal))
            .OrderByDescending(record => record.CreatedAt)
            .ToArray();
        return Task.FromResult(records);
    }

    public async Task<int> SweepInterruptedAsync(CancellationToken cancellationToken = default)
    {
        // 进程内等待无法跨重启：残留 Pending 一律按 Timeout 收敛，只改状态不执行。
        int swept = store is null ? 0 : await store.MarkInterruptedAsync(cancellationToken).ConfigureAwait(false);
        foreach (KeyValuePair<string, PendingApproval> entry in _pending)
        {
            ToolApprovalState state = await FinalizeAsync(entry.Value, ToolApprovalState.Timeout, "system:restart").ConfigureAwait(false);
            if (state == ToolApprovalState.Timeout)
            {
                swept++;
            }
        }
        return swept;
    }

    private PendingApproval Resolve(string approvalId) =>
        _pending.TryGetValue(approvalId, out PendingApproval? approval)
            ? approval
            : throw new InvalidOperationException($"Unknown approval '{approvalId}'.");

    /// <summary>终态迁移：进程内锁保证单次，持久层原子迁移保证跨路径（决策端点 vs 超时）一致。</summary>
    private async Task<ToolApprovalState> FinalizeAsync(PendingApproval approval, ToolApprovalState target, string decidedBy)
    {
        if (!approval.TryFinalize(target, decidedBy, out bool won) || !won)
        {
            return approval.Snapshot().State;
        }
        if (store != null)
        {
            ToolApprovalRecord snapshot = approval.Snapshot();
            ToolApprovalRecord? persisted = await store.TransitionAsync(
                snapshot.TenantId, snapshot.ApprovalId, ToolApprovalState.Pending, target, decidedBy).ConfigureAwait(false);
            if (persisted is not null)
            {
                approval.Adopt(persisted);
            }
        }
        approval.Release(target);
        _archive?.AddOrUpdate(approval.Snapshot().ApprovalId, approval.Snapshot(), (_, _) => approval.Snapshot());
        _pending.TryRemove(approval.Snapshot().ApprovalId, out _);
        return target;
    }

    private async Task<ToolApprovalRecord?> FinalizeArchiveAsync(ToolApprovalRecord record, bool approved, string decidedBy)
    {
        ToolApprovalRecord decided = record with
        {
            State = approved ? ToolApprovalState.Approved : ToolApprovalState.Denied,
            DecidedBy = decidedBy,
            DecidedAt = DateTimeOffset.UtcNow
        };
        _archive?.TryUpdate(record.ApprovalId, decided, record);
        return decided;
    }

    private async Task<ToolApprovalRecord?> ExpireIfDueAsync(PendingApproval approval)
    {
        ToolApprovalRecord snapshot = approval.Snapshot();
        if (snapshot.State == ToolApprovalState.Pending && snapshot.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            await FinalizeAsync(approval, ToolApprovalState.Timeout, "system:timeout").ConfigureAwait(false);
            return approval.Snapshot();
        }
        return null;
    }

    /// <summary>单条审批的进程内状态：锁内迁移状态，TaskCompletionSource 释放等待方。</summary>
    private sealed class PendingApproval(ToolApprovalRecord initial)
    {
        private readonly object _gate = new();
        private ToolApprovalRecord _record = initial;
        private readonly TaskCompletionSource<ToolApprovalState> _decision =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task<ToolApprovalState> Decision => _decision.Task;

        internal ToolApprovalRecord Snapshot()
        {
            lock (_gate)
            {
                return _record;
            }
        }

        /// <summary>迁移状态；返回是否由本次调用胜出（won=false 表示已终态）。</summary>
        internal bool TryFinalize(ToolApprovalState target, string decidedBy, out bool won)
        {
            lock (_gate)
            {
                if (_record.State != ToolApprovalState.Pending)
                {
                    won = false;
                    return false;
                }
                _record = _record with
                {
                    State = target,
                    DecidedBy = decidedBy,
                    DecidedAt = DateTimeOffset.UtcNow
                };
                won = true;
                return true;
            }
        }

        /// <summary>持久层迁移成功后采纳其快照（保留持久层时间戳），再释放等待方。</summary>
        internal void Adopt(ToolApprovalRecord persisted)
        {
            lock (_gate)
            {
                _record = persisted;
            }
        }

        internal void Release(ToolApprovalState state) => _decision.TrySetResult(state);

        internal void RecordExecution(ToolApprovalExecutionState execution, string? error)
        {
            lock (_gate)
            {
                _record = _record with { Execution = execution, ExecutionError = error };
            }
        }
    }
}
