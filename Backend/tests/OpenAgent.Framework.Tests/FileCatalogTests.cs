using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenAgent.Contracts.Files;
using OpenAgent.Framework.Entities;
using Xunit;

namespace OpenAgent.Framework.Tests;

public sealed class FileCatalogTests
{
    private static readonly FileAssetScope Scope = new() { TenantId = "t", UserId = "u", ConversationId = "a" };
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Fact]
    public async Task Catalog_ScopesPagesAndAnchorsByOwner()
    {
        string name = Guid.NewGuid().ToString();
        await using var services = new ServiceCollection()
            .AddDbContextFactory<OpenAgentDbContext>(options => options.UseInMemoryDatabase(name))
            .BuildServiceProvider();
        var factory = services.GetRequiredService<IDbContextFactory<OpenAgentDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        db.FileAssets.AddRange(Asset("b"), Asset("a"), Asset("foreign", user: "v"), Asset("other", tenant: "s"),
            Asset("hidden", state: FileAssetState.Failed), Asset("output", source: FileAssetSource.Skill));
        db.Conversations.AddRange(
            new ConversationEntity { ConversationId = "a", TenantId = "t", UserId = "u" },
            new ConversationEntity { ConversationId = "b", TenantId = "t", UserId = "u" },
            new ConversationEntity { ConversationId = "deleted", TenantId = "t", UserId = "u", IsDeletedByUser = true });
        foreach (string id in new[] { "a", "b", "deleted" })
        {
            db.ConversationMessages.Add(new() { MessageId = "m" + id, ConversationId = id, Role = "user", Content = "" });
            db.MessageFileReferences.Add(new()
            {
                MessageId = "m" + id, FileId = "b", CreatedAt = Now.AddDays(id == "a" ? -1 : id == "b" ? 0 : -2)
            });
        }
        db.FileShareLinks.AddRange(Share("active"), Share("expired", expired: true), Share("revoked", revoked: true),
            Share("exhausted", exhausted: true), Share("foreign", user: "v"), Share("other", tenant: "s"));
        await db.SaveChangesAsync();

        var catalog = new EfCoreFileCatalog(factory);
        var all = await catalog.ListAsync(Scope, "all", "", 0, 10, default);
        Assert.Equal(3, all.Items.Count);
        Assert.Equal("outputs", Assert.Single(all.Items, file => file.FileId == "output").Source);
        Assert.Equal(2, all.Items.Count(file => file.Source == "uploads"));
        var first = await catalog.ListAsync(Scope, "uploads", "Report", 0, 1, default);
        Assert.Equal(1, first.NextSkip);
        var item = Assert.Single(first.Items);
        Assert.Equal(("b", "a", "ma"), (item.FileId, item.ConversationId, item.MessageId));
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(first));
        var last = await catalog.ListAsync(Scope, "uploads", "", 1, 1, default);
        Assert.Equal("a", Assert.Single(last.Items).FileId);
        Assert.Null(last.NextSkip);
        var outputs = await catalog.ListAsync(Scope, "outputs", "", 0, 10, default);
        Assert.Equal("output", Assert.Single(outputs.Items).FileId);
        var shares = await catalog.ListAsync(Scope, "shares", "", 0, 10, default);
        Assert.Equal(4, shares.Items.Count);
        Assert.All(shares.Items, s => Assert.Equal(s.ShareId, s.Status));
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(shares));
        Assert.True(await catalog.OwnsConversationAsync(Scope, default));
        foreach (var (tenant, user, conversation) in new[] { ("s", "u", "a"), ("t", "v", "a"), ("t", "u", "deleted") })
        {
            Assert.False(await catalog.OwnsConversationAsync(new()
            {
                TenantId = tenant, UserId = user, ConversationId = conversation
            }, default));
        }
    }

    private static FileAssetEntity Asset(string id, string tenant = "t", string user = "u",
        FileAssetSource source = FileAssetSource.UserUpload, FileAssetState state = FileAssetState.Ready) => new()
    {
        FileId = id, TenantId = tenant, OwnerUserId = user, Source = (int)source, State = (int)state,
        FileName = "report.txt", MediaType = "text/plain", ObjectKey = "secret", Sha256 = "secret", CreatedAt = Now
    };

    private static FileShareLinkEntity Share(string id, bool expired = false, bool revoked = false,
        bool exhausted = false, string tenant = "t", string user = "u") => new()
    {
        ShareIdHash = id, FileId = "a", TenantId = tenant, OwnerUserId = user, FileName = "report.txt",
        MediaType = "text/plain", ObjectKey = "secret", CreatedAt = Now, ExpiresAt = Now.AddDays(expired ? -1 : 1),
        RevokedAt = revoked ? Now : null, MaxDownloads = 1, DownloadCount = exhausted ? 1 : 0
    };
}
