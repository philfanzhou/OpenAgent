using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Skills;
using OpenAgent.Engine.Config;
using Xunit;

namespace OpenAgent.Engine.Tests.Skills;

public class SkillCatalogStoreTests
{
    [Fact]
    public async Task ReadAndWrite_DelegateToRepository()
    {
        var skill = CreateSkill("tenant-a", "database");
        var repository = new RecordingRepository(skill);
        SkillCatalogStore catalog = new(repository);

        Assert.Same(skill, await catalog.GetAsync("tenant-a", "lookup"));
        Assert.Contains(skill, await catalog.ListAsync("tenant-a"));
        await catalog.PublishAsync(CreateSkill("tenant-a", "updated"), SkillRevision.From(skill));
        await catalog.RemoveAsync("tenant-a", "lookup", new SkillRevision("2", null));

        Assert.Equal(["get", "list", "save", "delete"], repository.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task ReadAndWrite_RejectMissingTenant(string tenantId)
    {
        SkillCatalogStore catalog = new(new RecordingRepository());

        await Assert.ThrowsAsync<ArgumentException>(() => catalog.ListAsync(tenantId));
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.GetAsync(tenantId, "skill"));
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.RemoveAsync(tenantId, "skill", new SkillRevision("1", null)));
    }

    [Fact]
    public async Task Publish_RejectMissingSkillId()
    {
        SkillCatalogStore catalog = new(new RecordingRepository());

        await Assert.ThrowsAsync<ArgumentException>(
            () => catalog.PublishAsync(new SkillInstanceConfig { TenantId = "tenant-a", Id = "" }, null));
    }

    internal static SkillInstanceConfig CreateSkill(string tenantId, string description) => new()
    {
        TenantId = tenantId,
        Id = "lookup",
        Name = "lookup",
        Type = SkillTypes.AgentSkill,
        Description = description
    };

    private sealed class RecordingRepository(params SkillInstanceConfig[] skills) : ISkillDefinitionRepository
    {
        private readonly List<SkillInstanceConfig> _skills = [.. skills];
        internal List<string> Calls { get; } = [];

        public Task<SkillInstanceConfig?> GetAsync(string tenantId, string skillId, CancellationToken cancellationToken = default)
        {
            Calls.Add("get");
            return Task.FromResult(_skills.FirstOrDefault(skill => skill.Id == skillId));
        }

        public Task<IReadOnlyList<SkillInstanceConfig>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
        {
            Calls.Add("list");
            return Task.FromResult<IReadOnlyList<SkillInstanceConfig>>(_skills);
        }

        public Task<bool> SaveAsync(SkillInstanceConfig skill, SkillRevision? expected, CancellationToken cancellationToken = default)
        {
            Calls.Add("save");
            return Task.FromResult(true);
        }

        public Task<bool> DeleteAsync(string tenantId, string skillId, SkillRevision expected, CancellationToken cancellationToken = default)
        {
            Calls.Add("delete");
            return Task.FromResult(true);
        }
    }
}
