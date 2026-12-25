using Microsoft.EntityFrameworkCore;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Framework.Skills;
using Xunit;

namespace OpenAgent.Framework.Tests;

public sealed class SkillDefinitionRepositoryTests
{
    private const string Variable = "OPENAGENT_TEST_TASK_DATABASE";
    private sealed class TaskDatabaseFactAttribute : FactAttribute
    {
        public TaskDatabaseFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
                Skip = $"Set {Variable} to a migrated PostgreSQL test database.";
        }
    }

    private sealed class Contexts : IDbContextFactory<OpenAgentDbContext>
    {
        public OpenAgentDbContext CreateDbContext() => new(new DbContextOptionsBuilder<OpenAgentDbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable(Variable)).Options);
    }

    [TaskDatabaseFact]
    public async Task StaleSkillEditsCannotReverseAnOwnershipChangeOrDeletion()
    {
        var repository = new EfCoreSkillDefinitionRepository(new Contexts());
        string tenant = Guid.NewGuid().ToString("N");
        const string id = "demo";
        try
        {
            await repository.UpsertAsync(new() { TenantId = tenant, Id = id, AgentIds = ["a", "b"] });
            var stale = (await repository.GetAsync(tenant, id))!;
            var updated = (await repository.GetAsync(tenant, id))!;
            updated.AgentIds = ["a"];
            await repository.UpsertAsync(updated);
            stale.Description = "late";
            await Assert.ThrowsAsync<ResourceConflictException>(() => repository.UpsertAsync(stale));
            var latest = (await repository.GetAsync(tenant, id))!;
            Assert.Equal("a", Assert.Single(latest.AgentIds!));
            await repository.DeleteAsync(tenant, id);
            await Assert.ThrowsAsync<ResourceConflictException>(() => repository.UpsertAsync(latest));
            Assert.Null(await repository.GetAsync(tenant, id));
        }
        finally
        {
            await repository.DeleteAsync(tenant, id);
        }
    }
}
