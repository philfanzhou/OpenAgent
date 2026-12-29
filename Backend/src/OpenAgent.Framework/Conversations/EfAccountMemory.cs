using Microsoft.EntityFrameworkCore;
using OpenAgent.Contracts.Conversation;

namespace OpenAgent.Framework.Conversations;

internal sealed class EfAccountMemory(IDbContextFactory<OpenAgentDbContext> contexts) : IAccountMemory
{
    public async Task<string?> ReadAsync(string tenant, string user, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.AccountMemory.Where(row => row.TenantId == tenant && row.UserId == user)
            .Select(row => row.Note).SingleOrDefaultAsync(ct).ConfigureAwait(false);
    }

    public async Task WriteAsync(string tenant, string user, string? note, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant);
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        if (note == null)
        {
            await db.AccountMemory.Where(row => row.TenantId == tenant && row.UserId == user)
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);
            return;
        }

        // A single statement also handles concurrent first writes from different Engines.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO openagent.account_memory ("TenantId", "UserId", "Note")
            VALUES ({tenant}, {user}, {note})
            ON CONFLICT ("TenantId", "UserId") DO UPDATE SET "Note" = EXCLUDED."Note"
            """, ct).ConfigureAwait(false);
    }
}
