using Microsoft.EntityFrameworkCore;
using OpenAgent.Application.Approvals;
using OpenAgent.Contracts.Approvals;
using OpenAgent.Framework;
using OpenAgent.Framework.Approvals;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public sealed class ApprovalDatabaseTests
{
    private const string Variable = "OPENAGENT_TEST_APPROVAL_DATABASE";

    private sealed class ApprovalDatabaseFactAttribute : FactAttribute
    {
        public ApprovalDatabaseFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
                Skip = $"Set {Variable} to an isolated PostgreSQL test database.";
        }
    }

    private sealed class Factory : IDbContextFactory<OpenAgentDbContext>
    {
        public OpenAgentDbContext CreateDbContext() => new(new DbContextOptionsBuilder<OpenAgentDbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable(Variable)).Options);
    }

    [ApprovalDatabaseFact]
    public async Task SeparateEngines_RespectDurableDecisionAcrossRestartAndRaces()
    {
        Factory factory = new();
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        ToolApprovalService first = new(new EfToolApprovalStore(factory));
        ToolApprovalService second = new(new EfToolApprovalStore(factory));
        string tenant = Guid.NewGuid().ToString("N");
        var request = new ToolApprovalRequest(tenant, "user", "conv", "turn", "test", "call", "{}", TimeSpan.FromMinutes(1));
        var id = (await first.OpenAsync(request)).ApprovalId;
        await second.SweepInterruptedAsync();
        Assert.Equal(ToolApprovalState.Pending, (await second.GetAsync(tenant, id))!.State);
        var wait = first.AwaitAsync(id, TimeSpan.FromSeconds(5));
        Assert.True((await second.DecideAsync(tenant, id, false, "user"))!.Applied);
        Assert.False((await first.DecideAsync(tenant, id, true, "user"))!.Applied);
        Assert.Equal(ToolApprovalState.Denied, (await wait).State);

        id = (await first.OpenAsync(request)).ApprovalId;
        wait = first.AwaitAsync(id, TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => first.AwaitAsync(id, TimeSpan.FromSeconds(1)));
        await second.DecideAsync(tenant, id, true, "user");
        Assert.Equal(ToolApprovalState.Approved, (await wait.WaitAsync(TimeSpan.FromSeconds(4))).State);

        id = (await first.OpenAsync(request)).ApprovalId;
        var decisions = await Task.WhenAll(first.DecideAsync(tenant, id, true, "user"),
            second.DecideAsync(tenant, id, false, "user"));
        var winner = Assert.Single(decisions.Where(d => d!.Applied))!.Approval.State;
        Assert.Equal(winner, (await first.AwaitAsync(id, TimeSpan.FromSeconds(2))).State);
        Assert.All(decisions, d => Assert.Equal(winner, d!.Approval.State));

        id = (await first.OpenAsync(request with { Timeout = TimeSpan.FromMilliseconds(10) })).ApprovalId;
        await Task.Delay(50);
        Assert.False((await second.DecideAsync(tenant, id, true, "user"))!.Applied);
        Assert.Equal(ToolApprovalState.Timeout, (await first.AwaitAsync(id, TimeSpan.FromSeconds(2))).State);
    }
}
