using OpenAgent.Contracts.Security;

namespace OpenAgent.Contracts.Configuration;

/// <summary>Selectable connections only. Never serialize management profiles on the chat surface.</summary>
public sealed record ModelChoice(string Id, string Name, string ModelId, int ContextTokens);

public interface IModelCatalog
{
    Task<IReadOnlyList<ModelChoice>> ListAsync(
        string tenantId, IAgentUserContext user, CancellationToken cancellationToken);
}
