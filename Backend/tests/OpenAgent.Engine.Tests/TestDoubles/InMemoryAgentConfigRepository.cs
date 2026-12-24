using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;

namespace OpenAgent.Engine.Tests.TestDoubles;

/// <summary>
/// 按租户与 AgentId 保存整份 Agent 配置实体的内存仓储；保存时递增版本号。
/// </summary>
internal sealed class InMemoryAgentConfigRepository : IAgentConfigRepository
{
    private readonly Dictionary<(string TenantId, string AgentId), AgentConfigEntity> _entities = [];

    internal void Seed(string tenantId, string agentId, Action<AgentConfig>? configure = null)
    {
        AgentConfigEntity entity = new() { AgentId = agentId, TenantId = tenantId, Name = agentId, CurrentVersion = "0" };
        configure?.Invoke(entity.Config);
        _entities[(tenantId, agentId)] = entity;
    }

    public Task<AgentConfigEntity?> GetAsync(
        string tenantId,
        string agentId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(_entities.GetValueOrDefault((tenantId, agentId)));

    public Task<IReadOnlyList<AgentConfigEntity>> ListAsync(
        string? tenantId = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AgentConfigEntity>>(_entities.Values
            .Where(entity => tenantId == null || entity.TenantId == tenantId)
            .OrderBy(entity => entity.AgentId, StringComparer.Ordinal)
            .ToArray());

    public Task<AgentConfigEntity?> UpsertAsync(
        string tenantId,
        string agentId,
        AgentConfigEntity entity,
        string? expectedVersion,
        CancellationToken cancellationToken = default)
    {
        entity.TenantId = tenantId;
        entity.AgentId = agentId;
        entity.CurrentVersion = (long.TryParse(entity.CurrentVersion, out long version) ? version + 1 : 1)
            .ToString(System.Globalization.CultureInfo.InvariantCulture);
        _entities[(tenantId, agentId)] = entity;
        return Task.FromResult<AgentConfigEntity?>(entity);
    }
}
