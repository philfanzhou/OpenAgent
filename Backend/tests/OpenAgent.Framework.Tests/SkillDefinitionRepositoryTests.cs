using Microsoft.EntityFrameworkCore;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Framework.Skills;
using Xunit;

namespace OpenAgent.Framework.Tests;

public sealed class SkillDefinitionRepositoryTests : IDbContextFactory<OpenAgentDbContext>
{
    private const string Variable = "OPENAGENT_TEST_SKILL_DATABASE";

    private sealed class SkillDatabaseFactAttribute : FactAttribute
    {
        public SkillDatabaseFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
                Skip = $"Set {Variable} to a migrated PostgreSQL test database.";
        }
    }

    public OpenAgentDbContext CreateDbContext() => new(new DbContextOptionsBuilder<OpenAgentDbContext>()
        .UseNpgsql(Environment.GetEnvironmentVariable(Variable)).Options);

    [SkillDatabaseFact]
    public async Task StatusChange_NeverRestoresReplacedOrDeletedPackages()
    {
        var repository = new EfCoreSkillDefinitionRepository(this);
        string tenant = Guid.NewGuid().ToString("N");
        const string id = "reports";
        try
        {
            await repository.UpsertAsync(new SkillInstanceConfig
            {
                TenantId = tenant, Id = id, Name = id, ObjectKey = "original", AgentIds = ["sales"]
            });
            var first = (await repository.GetAsync(tenant, id))!;
            Assert.True(await repository.TrySetEnabledAsync(first, false, default));
            var disabled = (await repository.GetAsync(tenant, id))!;
            Assert.False(disabled.Enabled);
            Assert.Equal(["sales"], disabled.AgentIds);
            first.ObjectKey = "replacement";
            first.AgentIds = ["support"];
            first.Enabled = false;
            await repository.UpsertAsync(first);
            Assert.False(await repository.TrySetEnabledAsync(disabled, true, default));
            var replacement = (await repository.GetAsync(tenant, id))!;
            Assert.Equal("replacement", replacement.ObjectKey);
            Assert.Equal(["support"], replacement.AgentIds);
            Assert.True(await repository.DeleteAsync(tenant, id));
            Assert.False(await repository.TrySetEnabledAsync(replacement, true, default));
            Assert.Null(await repository.GetAsync(tenant, id));
        }
        finally
        {
            await repository.DeleteAsync(tenant, id);
        }
    }
}
