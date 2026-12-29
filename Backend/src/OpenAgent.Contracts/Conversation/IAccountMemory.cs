namespace OpenAgent.Contracts.Conversation;

/// <summary>Explicit user preferences shared across ordinary conversations within a tenant.</summary>
public interface IAccountMemory
{
    Task<string?> ReadAsync(string tenant, string user, CancellationToken ct);
    Task WriteAsync(string tenant, string user, string? note, CancellationToken ct);
}
