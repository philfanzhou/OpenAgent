namespace OpenAgent.Contracts.Configuration;

public interface IRuntimeProfileRepository
{
    Task<RuntimeProfile?> GetAsync(string tenantId, string id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RuntimeProfile>> ListAsync(string tenantId, CancellationToken cancellationToken = default);
    /// <summary>Returns false if another profile already owns the ID on a create-only write.</summary>
    Task<bool> SaveAsync(string tenantId, RuntimeProfile profile, bool createOnly = false, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(string tenantId, string id, CancellationToken cancellationToken = default);
}
