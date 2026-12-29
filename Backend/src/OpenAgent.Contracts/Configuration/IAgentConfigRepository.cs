using OpenAgent.Contracts.Models;

namespace OpenAgent.Contracts.Configuration;

/// <summary>
/// Durable storage boundary for complete Agent configuration documents.
/// </summary>
public interface IAgentConfigRepository
{
    Task<AgentConfigEntity?> GetAsync(
        string tenantId,
        string agentId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentConfigEntity>> ListAsync(
        string? tenantId = null,
        CancellationToken cancellationToken = default);

    /// <summary>Tenant catalog without instructions, credentials or capability bindings.</summary>
    async Task<IReadOnlyList<AgentSummary>> ListSummariesAsync(
        string tenantId, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<AgentConfigEntity> entities = await ListAsync(tenantId, cancellationToken).ConfigureAwait(false);
        return entities.Select(entity => new AgentSummary
        {
            TenantId = entity.TenantId,
            AgentId = entity.AgentId,
            Name = entity.Name,
            Description = entity.Description,
            Status = (int)entity.Status,
            CurrentVersion = entity.CurrentVersion,
            HasEmbeddedModel = entity.Config.OpenCode?.Model != null,
            DefaultLlmProfileId = entity.Config.OpenCode?.DefaultLlmProfileId
        }).ToArray();
    }

    /// <summary>
    /// Creates or replaces an Agent configuration using optimistic concurrency.
    /// An absent or blank expected version requires the row to be absent.
    /// Returns <see langword="null"/> when the expected version is stale, the
    /// Agent belongs to another tenant, or a concurrent create wins the race.
    /// </summary>
    Task<AgentConfigEntity?> UpsertAsync(
        string tenantId,
        string agentId,
        AgentConfigEntity entity,
        string? expectedVersion,
        CancellationToken cancellationToken = default);
}
