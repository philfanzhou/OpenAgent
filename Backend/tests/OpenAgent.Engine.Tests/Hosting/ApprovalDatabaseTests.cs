using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenAgent.Application.Approvals;
using OpenAgent.Contracts.Approvals;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Host.Endpoints.Approvals;
using OpenAgent.Engine.Host.Middleware;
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
    public async Task SingleEngine_RespectsDurableDecisionsAndExpiry()
    {
        Factory factory = new();
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        ToolApprovalService service = new(new EfToolApprovalStore(factory));
        string tenant = Guid.NewGuid().ToString("N");
        var request = new ToolApprovalRequest(tenant, "user", "conv", "turn", "test", "call", "{}", TimeSpan.FromMinutes(1));
        var id = (await service.OpenAsync(request)).ApprovalId;
        var wait = service.AwaitAsync(id, TimeSpan.FromSeconds(5));
        Assert.True((await service.DecideAsync(tenant, id, false, "user"))!.Applied);
        Assert.False((await service.DecideAsync(tenant, id, true, "user"))!.Applied);
        Assert.Equal(ToolApprovalState.Denied, (await wait).State);

        id = (await service.OpenAsync(request)).ApprovalId;
        wait = service.AwaitAsync(id, TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.AwaitAsync(id, TimeSpan.FromSeconds(1)));
        await service.DecideAsync(tenant, id, true, "user");
        Assert.Equal(ToolApprovalState.Approved, (await wait.WaitAsync(TimeSpan.FromSeconds(4))).State);

        id = (await service.OpenAsync(request)).ApprovalId;
        var decisions = await Task.WhenAll(service.DecideAsync(tenant, id, true, "user"),
            service.DecideAsync(tenant, id, false, "user"));
        var winner = Assert.Single(decisions.Where(d => d!.Applied))!.Approval.State;
        Assert.Equal(winner, (await service.AwaitAsync(id, TimeSpan.FromSeconds(2))).State);
        Assert.All(decisions, d => Assert.Equal(winner, d!.Approval.State));

        id = (await service.OpenAsync(request with { Timeout = TimeSpan.FromMilliseconds(10) })).ApprovalId;
        await Task.Delay(50);
        Assert.False((await service.DecideAsync(tenant, id, true, "user"))!.Applied);
        Assert.Equal(ToolApprovalState.Timeout, (await service.AwaitAsync(id, TimeSpan.FromSeconds(2))).State);
    }

    [ApprovalDatabaseFact]
    public async Task OverlappingStartup_PreservesActiveApprovalAndOnlyOwnerCanDecide()
    {
        Factory factory = new();
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        var store = new EfToolApprovalStore(factory);
        var owner = new ToolApprovalService(store);
        var other = new ToolApprovalService(new EfToolApprovalStore(new Factory()));
        string tenant = Guid.NewGuid().ToString("N");
        var active = await owner.OpenAsync(new(tenant, "user", "conv", "turn", "test", "call", "{}", TimeSpan.FromMinutes(5)));
        var wait = owner.AwaitAsync(active.ApprovalId, TimeSpan.FromSeconds(30));
        var expired = await store.CreateAsync(active with
        {
            ApprovalId = Guid.NewGuid().ToString("N"), CreatedAt = active.CreatedAt.AddMinutes(-10),
            ExpiresAt = active.CreatedAt.AddMinutes(-1)
        });
        var abandoned = await store.CreateAsync(active with
        {
            ApprovalId = Guid.NewGuid().ToString("N"), CreatedAt = active.CreatedAt.AddHours(-27),
            ExpiresAt = DateTimeOffset.MaxValue
        });

        await other.SweepInterruptedAsync();
        Assert.Equal(ToolApprovalState.Pending, (await store.GetAsync(tenant, active.ApprovalId))!.State);
        Assert.Equal("system:timeout", (await store.GetAsync(tenant, expired.ApprovalId))!.DecidedBy);
        Assert.Equal("system:restart", (await store.GetAsync(tenant, abandoned.ApprovalId))!.DecidedBy);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IToolApprovalService>(other);
        await using var app = builder.Build();
        var user = new AgentUserContext { TenantId = tenant, UserId = "user", IsAuthenticated = true };
        app.Use((context, next) =>
        {
            context.Features.Set(new AgentRequestFeature("trace", user));
            return next();
        });
        app.MapGroup("/api/v1/agent").MapApprovals();
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var response = await client.PostAsync($"/api/v1/agent/conversations/conv/approvals/{active.ApprovalId}/approve", null);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("approval_not_local", await response.Content.ReadAsStringAsync());

        Assert.True((await owner.DecideAsync(tenant, active.ApprovalId, false, "user"))!.Applied);
        Assert.Equal(ToolApprovalState.Denied, (await wait).State);
        await other.SweepInterruptedAsync();
        Assert.Equal(ToolApprovalState.Denied, (await other.GetAsync(tenant, active.ApprovalId))!.State);
    }
}
