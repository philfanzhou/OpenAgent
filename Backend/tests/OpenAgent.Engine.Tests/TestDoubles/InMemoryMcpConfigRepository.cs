using OpenAgent.Contracts.Configuration;

namespace OpenAgent.Engine.Tests.TestDoubles;

/// <summary>
/// 按租户与名称保存 MCP server 定义的内存仓储。与 PostgreSQL 仓储一样，GetAsync 返回
/// 共享实例（生产实现带读缓存），调用方不能原地修改。
/// </summary>
internal sealed class InMemoryMcpConfigRepository : IMcpConfigRepository
{
    private readonly Dictionary<(string TenantId, string Name), McpServerConfig> _servers = [];

    internal void Seed(string tenantId, McpServerConfig server) => _servers[(tenantId, server.Name)] = server;

    public Task<McpServerConfig?> GetAsync(string tenantId, string id, CancellationToken cancellationToken = default) =>
        Task.FromResult(_servers.GetValueOrDefault((tenantId, id)));

    public Task<IReadOnlyList<McpServerConfig>> ListAsync(string tenantId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<McpServerConfig>>(_servers.Values
            .Where(server => server.TenantId == tenantId || string.IsNullOrEmpty(server.TenantId))
            .OrderBy(server => server.Name, StringComparer.Ordinal)
            .ToArray());

    public Task SaveAsync(string tenantId, McpServerConfig server, CancellationToken cancellationToken = default)
    {
        server.TenantId = tenantId;
        _servers[(tenantId, server.Name)] = server;
        return Task.CompletedTask;
    }

    public Task<bool> DeleteAsync(string tenantId, string id, CancellationToken cancellationToken = default) =>
        Task.FromResult(_servers.Remove((tenantId, id)));
}
