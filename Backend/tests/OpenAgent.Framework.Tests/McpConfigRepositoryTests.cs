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
    public async Task ProfileSavePreservesConcurrentToolPolicy()
    {
        var repo = new McpConfigRepository(this);
        var server = new McpServerConfig { Name = "docs", Url = "https://example.test/mcp" };
        Assert.True(await repo.SaveAsync("tenant", server, null));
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
        Assert.True(await repo.SaveAsync("tenant", server, expected));
        var saved = await repo.GetCurrentAsync("tenant", "docs");
        Assert.Equal("2025-06-18", saved!.ProtocolVersion);
        Assert.Equal("search", Assert.Single(saved.DisabledTools));
    }

    [Fact]
    public async Task ReassignmentInvalidatesConcurrentDefinitionToolAndDeleteRequests()
    {
        var repo = new McpConfigRepository(this);
        var server = new McpServerConfig { Name = "docs", Url = "https://example.test/mcp", AgentIds = [] };
        Assert.True(await repo.SaveAsync("tenant", server, null));
        var stale = (await repo.GetCurrentAsync("tenant", "docs"))!;
        beforeSave = async () =>
        {
            var claimed = (await repo.GetCurrentAsync("tenant", "docs"))!;
            claimed.AgentIds = ["agent-b"];
            Assert.True(await repo.SaveAsync("tenant", claimed, stale));
        };

        server.AgentIds = ["agent-a"];
        Assert.False(await repo.SaveAsync("tenant", server, stale));
        Assert.False(await repo.SaveAsync("tenant", server, null));
        Assert.False(await repo.SaveAsync("tenant", server, stale));
        Assert.False(await repo.SetToolAsync("tenant", stale, "search", false, default));
        Assert.False(await repo.DeleteAsync("tenant", stale));
        var saved = (await repo.GetCurrentAsync("tenant", "docs"))!;
        Assert.Equal(["agent-b"], saved.AgentIds);
        Assert.True(await repo.DeleteAsync("tenant", saved));
        Assert.False(await repo.SaveAsync("tenant", server, saved));
    }
}
