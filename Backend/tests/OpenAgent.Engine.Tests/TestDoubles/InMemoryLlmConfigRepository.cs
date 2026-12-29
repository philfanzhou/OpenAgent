using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;

namespace OpenAgent.Engine.Tests.TestDoubles;

/// <summary>按租户与 Id 保存模型连接的内存仓储。</summary>
internal sealed class InMemoryLlmConfigRepository : ILlmConfigRepository
{
    private readonly Dictionary<(string TenantId, string Id), LlmProviderProfile> _profiles = [];

    internal void Seed(LlmProviderProfile profile) => _profiles[(profile.TenantId, profile.Id)] = profile;

    internal void Seed(string tenantId, string id) => _profiles[(tenantId, id)] = new()
    {
        TenantId = tenantId,
        Id = id,
        Name = id,
        ModelId = "model",
        Endpoint = "https://model.test/v1",
        ContextTokens = 8192
    };

    public Task<LlmProviderProfile?> GetAsync(
        string tenantId, string profileId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_profiles.GetValueOrDefault((tenantId, profileId)));

    public Task<IReadOnlyList<LlmProviderProfile>> ListAsync(string? tenantId = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<LlmProviderProfile>>(_profiles.Values
            .Where(profile => tenantId == null || profile.TenantId == tenantId)
            .ToArray());

    public Task<bool> TryCreateAsync(string tenantId, LlmProviderProfile profile, CancellationToken cancellationToken = default) =>
        Task.FromResult(_profiles.TryAdd((tenantId, profile.Id), profile));

    public Task<LlmProviderProfile> UpsertAsync(
        string tenantId, string profileId, LlmProviderProfile profile, CancellationToken cancellationToken = default)
    {
        _profiles[(tenantId, profileId)] = profile;
        return Task.FromResult(profile);
    }

    public Task<bool> DeleteAsync(string tenantId, string profileId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_profiles.Remove((tenantId, profileId)));
}
