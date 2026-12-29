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
    // Compare against the same definition that passed the ownership check. A null snapshot means create only.
    Task<bool> SaveAsync(string tenantId, McpServerConfig server, McpServerConfig? expected, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(string tenantId, McpServerConfig expected, CancellationToken cancellationToken = default);
}
