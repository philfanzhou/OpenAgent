using Microsoft.EntityFrameworkCore;
using OpenAgent.Contracts.Approvals;
using OpenAgent.Framework.Entities;

namespace OpenAgent.Framework.Approvals;

/// <summary>
/// tool_approvals 表的持久化实现：Pending→终态迁移使用
/// UPDATE ... WHERE state = Pending 的原子条件更新，并发决策只有一次生效。
/// 每次操作独立创建 DbContext（IDbContextFactory），可被单例审批服务与
/// HTTP 决策端点并发使用。
/// </summary>
public sealed class EfToolApprovalStore(IDbContextFactory<OpenAgentDbContext> contexts)
    : IToolApprovalStore
{
    public async Task<ToolApprovalRecord> CreateAsync(ToolApprovalRecord record, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        database.ToolApprovals.Add(ToEntity(record));
        await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return record;
    }

    public async Task<ToolApprovalRecord?> GetAsync(string tenantId, string approvalId, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        ToolApprovalEntity? entity = await database.ToolApprovals
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.ApprovalId == approvalId && item.TenantId == tenantId, cancellationToken)
            .ConfigureAwait(false);
        return entity is null ? null : ToRecord(entity);
    }

    public async Task<IReadOnlyList<ToolApprovalRecord>> ListAsync(string tenantId, string conversationId, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        List<ToolApprovalEntity> entities = await database.ToolApprovals
            .AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.ConversationId == conversationId)
            .OrderByDescending(item => item.CreatedAt)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return entities.Select(ToRecord).ToArray();
    }

    public async Task<ToolApprovalRecord?> TransitionAsync(
        string tenantId,
        string approvalId,
        ToolApprovalState from,
        ToolApprovalState to,
        string decidedBy,
        CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        int updated = await database.ToolApprovals
            .Where(item => item.ApprovalId == approvalId && item.TenantId == tenantId && item.State == (int)from)
            .Where(item => to == ToolApprovalState.Timeout || item.ExpiresAt > DateTimeOffset.UtcNow)
            .ExecuteUpdateAsync(set => set
                .SetProperty(item => item.State, (int)to)
                .SetProperty(item => item.DecidedBy, decidedBy)
                .SetProperty(item => item.DecidedAt, DateTimeOffset.UtcNow), cancellationToken)
            .ConfigureAwait(false);
        if (updated == 0)
        {
            return null;
        }
        return await GetAsync(tenantId, approvalId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> MarkExecutionAsync(
        string tenantId,
        string approvalId,
        ToolApprovalExecutionState execution,
        string? error,
        CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        int updated = await database.ToolApprovals
            .Where(item => item.ApprovalId == approvalId && item.TenantId == tenantId && item.State == (int)ToolApprovalState.Approved)
            .ExecuteUpdateAsync(set => set
                .SetProperty(item => item.Execution, (int)execution)
                .SetProperty(item => item.ExecutionError, error is null ? null : error.Length > 2048 ? error[..2048] : error), cancellationToken)
            .ConfigureAwait(false);
        return updated > 0;
    }

    public async Task<int> MarkInterruptedAsync(CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext database = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var cutoff = now - ExecutionRecoveryWindow.MaxAge;
        return await database.ToolApprovals
            .Where(item => item.State == (int)ToolApprovalState.Pending &&
                (item.ExpiresAt <= now || item.CreatedAt < cutoff))
            .ExecuteUpdateAsync(set => set
                .SetProperty(item => item.State, (int)ToolApprovalState.Timeout)
                .SetProperty(item => item.DecidedBy, item => item.ExpiresAt <= now ? "system:timeout" : "system:restart")
                .SetProperty(item => item.DecidedAt, now), cancellationToken)
            .ConfigureAwait(false);
    }

    private static ToolApprovalEntity ToEntity(ToolApprovalRecord record) => new()
    {
        ApprovalId = record.ApprovalId,
        TenantId = record.TenantId,
        UserId = record.UserId,
        ConversationId = record.ConversationId,
        TurnId = record.TurnId,
        ToolName = record.ToolName,
        CallId = record.CallId,
        PreviewJson = record.PreviewJson,
        State = (int)record.State,
        Execution = (int)record.Execution,
        CreatedAt = record.CreatedAt,
        ExpiresAt = record.ExpiresAt,
        DecidedBy = record.DecidedBy,
        DecidedAt = record.DecidedAt,
        ExecutionError = record.ExecutionError
    };

    private static ToolApprovalRecord ToRecord(ToolApprovalEntity entity) => new()
    {
        ApprovalId = entity.ApprovalId,
        TenantId = entity.TenantId,
        UserId = entity.UserId,
        ConversationId = entity.ConversationId,
        TurnId = entity.TurnId,
        ToolName = entity.ToolName,
        CallId = entity.CallId,
        PreviewJson = entity.PreviewJson,
        State = (ToolApprovalState)entity.State,
        Execution = (ToolApprovalExecutionState)entity.Execution,
        CreatedAt = entity.CreatedAt,
        ExpiresAt = entity.ExpiresAt,
        DecidedBy = entity.DecidedBy,
        DecidedAt = entity.DecidedAt,
        ExecutionError = entity.ExecutionError
    };
}
