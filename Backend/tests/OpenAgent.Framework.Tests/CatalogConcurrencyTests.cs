using Microsoft.EntityFrameworkCore;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Framework.Configuration;
using OpenAgent.Framework.Skills;
using Xunit;

namespace OpenAgent.Framework.Tests;

public sealed class CatalogConcurrencyTests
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
    public async Task RecreatedMcpServerRejectsStaleProfileToolAndDeleteOperations()
    {
        var contexts = new Contexts();
        var writer = new McpConfigRepository(contexts);
        var other = new McpConfigRepository(contexts);
        string tenant = Guid.NewGuid().ToString("N");
        McpServerConfig Profile() => new() { Name = "docs", Url = "https://example.test", Revision = Guid.NewGuid() };
        try
        {
            await writer.SaveAsync(tenant, Profile(), null);
            var stale = Assert.Single(await writer.ListAsync(tenant));
            Assert.True(await other.DeleteAsync(tenant, (await other.GetCurrentAsync(tenant, "docs"))!));
            var replacement = Profile();
            await other.SaveAsync(tenant, replacement, null);
            await Assert.ThrowsAsync<ResourceConflictException>(() => writer.SaveAsync(tenant, Profile(), stale));
            Assert.False(await writer.SetToolAsync(tenant, stale, "search", false, default));
            await Assert.ThrowsAsync<ResourceConflictException>(() => writer.DeleteAsync(tenant, stale));
            var latest = (await writer.GetCurrentAsync(tenant, "docs"))!;
            Assert.Equal(replacement.Revision, latest.Revision);
            Assert.Empty(latest.DisabledTools);
            Assert.True(await writer.SetToolAsync(tenant, latest, "search", false, default));
            await writer.SaveAsync(tenant, Profile(), latest);
            Assert.Equal("search", Assert.Single((await other.GetCurrentAsync(tenant, "docs"))!.DisabledTools));
        }
        finally
        {
            await using var db = contexts.CreateDbContext();
            await db.McpConfigurations.Where(row => row.TenantId == tenant).ExecuteDeleteAsync();
        }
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
