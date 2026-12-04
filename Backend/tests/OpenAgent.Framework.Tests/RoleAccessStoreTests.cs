using Microsoft.EntityFrameworkCore;
using OpenAgent.Contracts.Security;
using OpenAgent.Framework.Security;
using Xunit;

namespace OpenAgent.Framework.Tests;

public sealed class RoleAccessStoreTests
{
    private const string ConnectionVariable = "OPENAGENT_TEST_ROLE_DATABASE";
    private const string Issuer = "https://identity.example";

    [RoleDatabaseFact]
    public async Task RegisterSsoUserAsync_ConcurrentFirstLogins_AssignsOneAdministratorPerTenant()
    {
        var options = new DbContextOptionsBuilder<OpenAgentDbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable(ConnectionVariable) ?? string.Empty)
            .Options;
        IDbContextFactory<OpenAgentDbContext> factory = new RoleContextFactory(options);
        var store = new RoleAccessStore(factory);
        string tenant = $"role-test-{Guid.NewGuid():N}";
        string otherTenant = $"{tenant}-other";
        SsoIdentity[] accounts = Enumerable.Range(0, 8).Select(index => new SsoIdentity(Issuer, $"user-{index}")).ToArray();

        try
        {
            bool[] results = await Task.WhenAll(accounts.Select(account =>
                store.RegisterSsoUserAsync(tenant, account, "same-name")));

            int winnerIndex = Assert.Single(Enumerable.Range(0, results.Length).Where(index => results[index]));
            SsoIdentity winner = accounts[winnerIndex];
            Assert.True(await store.IsAdministratorAsync(tenant, winner));
            Assert.False(await store.IsAdministratorAsync(tenant, winner with { Issuer = "https://other.example" }));
            Assert.True(await store.RegisterSsoUserAsync(tenant, winner, "renamed"));
            Assert.False(await store.IsAdministratorAsync(otherTenant, winner));

            SsoIdentity otherWinner = accounts[(winnerIndex + 1) % accounts.Length];
            Assert.True(await store.RegisterSsoUserAsync(otherTenant, otherWinner, "same-name"));
            Assert.False(await store.IsAdministratorAsync(tenant, otherWinner));
        }
        finally
        {
            await using OpenAgentDbContext database = await factory.CreateDbContextAsync();
            await database.RoleAccessAdministrators.Where(admin => admin.TenantId == tenant || admin.TenantId == otherTenant)
                .ExecuteDeleteAsync();
            await database.SsoUserRoles.Where(account => account.TenantId == tenant || account.TenantId == otherTenant)
                .ExecuteDeleteAsync();
        }
    }

    private sealed class RoleContextFactory(DbContextOptions<OpenAgentDbContext> options)
        : IDbContextFactory<OpenAgentDbContext>
    {
        public OpenAgentDbContext CreateDbContext() => new(options);
    }

    private sealed class RoleDatabaseFactAttribute : FactAttribute
    {
        public RoleDatabaseFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionVariable)))
            {
                Skip = $"Set {ConnectionVariable} to a migrated PostgreSQL test database.";
            }
        }
    }
}
