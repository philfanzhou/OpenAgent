using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Framework.Configuration;
using Xunit;

namespace OpenAgent.Framework.Tests;

public sealed class McpConfigRepositoryTests : SaveChangesInterceptor, IDbContextFactory<OpenAgentDbContext>
{
    private readonly string database = Guid.NewGuid().ToString();
    private Func<Task>? beforeSave;

    public OpenAgentDbContext CreateDbContext() => new(new DbContextOptionsBuilder<OpenAgentDbContext>()
        .UseInMemoryDatabase(database).AddInterceptors(this).Options);

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        var action = beforeSave;
        beforeSave = null;
        if (action != null) await action();
        return result;
    }

    [Fact]
    public async Task StaleProfileCannotRestoreRemovedOwnersOrRecreateADeletedServer()
    {
        var repo = new McpConfigRepository(this);
        var server = new McpServerConfig { Name = "docs", AgentIds = ["a", "b"] };
        await repo.SaveAsync("tenant", server, null);
        var stale = await repo.GetCurrentAsync("tenant", "docs");
        server.AgentIds = ["a"];
        await repo.SaveAsync("tenant", server, stale);
        await Assert.ThrowsAsync<ResourceConflictException>(() => repo.SaveAsync("tenant", stale!, stale));
        Assert.Equal("a", Assert.Single((await repo.GetCurrentAsync("tenant", "docs"))!.AgentIds!));
        await Assert.ThrowsAsync<ResourceConflictException>(() => repo.DeleteAsync("tenant", stale!));
        Assert.True(await repo.DeleteAsync("tenant", server));
        await Assert.ThrowsAsync<ResourceConflictException>(() => repo.SaveAsync("tenant", server, server));
        Assert.Null(await repo.GetCurrentAsync("tenant", "docs"));
    }

    [Fact]
    public async Task ProfileSavePreservesConcurrentToolPolicy()
    {
        var repo = new McpConfigRepository(this);
        var server = new McpServerConfig { Name = "docs", Url = "https://example.test/mcp" };
        await repo.SaveAsync("tenant", server, null);
        var expected = await repo.GetCurrentAsync("tenant", "docs");
        beforeSave = async () =>
        {
            // Simulate the independent tool update between profile read and write.
            await using var db = CreateDbContext();
            var row = await db.McpConfigurations.SingleAsync();
            var current = JsonSerializer.Deserialize<McpServerConfig>(row.DefinitionJson)!;
            current.DisabledTools = ["search"];
            row.DefinitionJson = JsonSerializer.Serialize(current);
            await db.SaveChangesAsync();
        };
        server.ProtocolVersion = "2025-06-18";
        await repo.SaveAsync("tenant", server, expected);
        var saved = await repo.GetCurrentAsync("tenant", "docs");
        Assert.Equal("2025-06-18", saved!.ProtocolVersion);
        Assert.Equal("search", Assert.Single(saved.DisabledTools));
    }
}
