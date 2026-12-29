using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Skills;
using OpenAgent.Contracts.Capabilities;

namespace OpenAgent.Engine.Abstractions;

internal interface ISkillCatalogStore : ISkillCatalog
{
    Task PublishAsync(SkillInstanceConfig skill, SkillRevision? expected, CancellationToken cancellationToken = default);
    Task RemoveAsync(
        string tenantId,
        string skillId,
        SkillRevision expected,
        CancellationToken cancellationToken = default);
}
