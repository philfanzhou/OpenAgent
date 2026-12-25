namespace OpenAgent.Contracts.Configuration;

public interface IMcpConfigRepository
{
    Task<McpServerConfig?> GetAsync(string tenantId, string id, CancellationToken cancellationToken = default);
    // Tool policies must be refreshed on each turn, including on other Engine instances.
    Task<McpServerConfig?> GetCurrentAsync(string tenantId, string id, CancellationToken cancellationToken = default)
        => GetAsync(tenantId, id, cancellationToken);
    Task<IReadOnlyList<McpServerConfig>> ListAsync(string tenantId, CancellationToken cancellationToken = default);
    Task<bool> SetToolAsync(string tenantId, McpServerConfig expected, string name, bool enabled, CancellationToken cancellationToken)
        => Task.FromResult(false);
    // Null expects a new name. Updates must match the authorized definition, except for independent tool toggles.
    Task SaveAsync(string tenantId, McpServerConfig server, McpServerConfig? expected, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(string tenantId, McpServerConfig expected, CancellationToken cancellationToken = default);
}
