namespace OpenAgent.Contracts.Skills;

public sealed record AgentSkillPackageMetadata(
    string Name,
    string Description,
    int SkillCount,
    int ResourceCount);
