using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Xunit;

namespace OpenAgent.Framework.Tests;

public sealed class ConversationTitlePersistenceModelTests
{
    [Fact]
    public void ConversationModel_TitleUpdate_KeepsVersionAsTheSoleConcurrencyGate()
    {
        var options = new DbContextOptionsBuilder<OpenAgentDbContext>()
            // This test only inspects EF metadata; it never opens a database connection.
            .UseNpgsql("Host=unit-test;Database=model-only;Username=model;Password=model")
            .Options;
        using var context = new OpenAgentDbContext(options);

        IEntityType conversation = Assert.IsAssignableFrom<IEntityType>(
            context.Model.FindEntityType("OpenAgent.Framework.Entities.ConversationEntity"));
        IProperty version = Assert.IsAssignableFrom<IProperty>(conversation.FindProperty("Version"));
        IProperty title = Assert.IsAssignableFrom<IProperty>(conversation.FindProperty("Title"));

        // 只改标题时以原版本号作并发条件、不递增版本；标题自身不参与并发判定。
        Assert.True(version.IsConcurrencyToken);
        Assert.False(title.IsConcurrencyToken);
        Assert.Equal(512, title.GetMaxLength());
    }
}
