using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Framework.Conversations;
using OpenAgent.Framework.Entities;
using Xunit;

namespace OpenAgent.Framework.Tests;

public sealed class LlmInteractionPersistenceModelTests
{
    [Fact]
    public async Task ListAsync_HistoricalRows_FiltersAndOrdersBeforePaging()
    {
        string database = Guid.NewGuid().ToString("N");
        ServiceCollection services = new();
        services.AddDbContextFactory<OpenAgentDbContext>(options => options.UseInMemoryDatabase(database));
        await using ServiceProvider provider = services.BuildServiceProvider();
        IDbContextFactory<OpenAgentDbContext> contexts = provider.GetRequiredService<IDbContextFactory<OpenAgentDbContext>>();
        static LlmInteractionEntity Row(string id, int index, string tenant = "t1", string conversation = "c1") => new()
        {
            InteractionId = id,
            TenantId = tenant,
            UserId = "user",
            ConversationId = conversation,
            TraceId = "trace",
            ModelId = "model",
            StartedAt = DateTimeOffset.UnixEpoch,
            CallIndex = index,
            PromptTokens = 10,
            CompletionTokens = 5,
            TotalTokens = 15,
            RequestJson = "{}"
        };

        await using (OpenAgentDbContext context = await contexts.CreateDbContextAsync())
        {
            context.LlmInteractions.AddRange(
                Row("another-tenant", 0, tenant: "t2"),
                Row("another-conversation", 0, conversation: "c2"),
                Row("second", 1), Row("first", 0), Row("third", 2));
            await context.SaveChangesAsync();
        }

        ILlmInteractionStore history = new EfCoreLlmInteractionStore(contexts);
        LlmInteractionRecord record = Assert.Single(await history.ListAsync("t1", "c1", skip: 1, take: 1));
        Assert.Equal("second", record.InteractionId);
        Assert.Equal("trace", record.TraceId);
        Assert.Equal("{}", record.RequestJson);
        Assert.Equal(15, record.TokenUsage?.TotalTokens);
    }

    [Fact]
    public void LlmInteractionModel_MapsTableColumnsAndIndexes()
    {
        using OpenAgentDbContext context = CreateModelOnlyContext();

        IEntityType entity = Assert.IsAssignableFrom<IEntityType>(
            context.Model.FindEntityType("OpenAgent.Framework.Entities.LlmInteractionEntity"));
        Assert.Equal("openagent.llm_interaction_logs", entity.GetSchema() + "." + entity.GetTableName());

        Assert.Equal("jsonb", entity.FindProperty("RequestJson")!.GetColumnType());
        Assert.Equal("jsonb", entity.FindProperty("ResponseJson")!.GetColumnType());
        Assert.Equal(1024, entity.FindProperty("ErrorMessage")!.GetMaxLength());
        Assert.False(entity.FindProperty("TraceId")!.IsNullable);
        Assert.True(entity.FindProperty("ConversationId")!.IsNullable);

        Assert.Contains(entity.GetIndexes(), index =>
            index.Properties.Select(property => property.Name).SequenceEqual(
                ["TenantId", "ConversationId", "StartedAt"]));
        Assert.Contains(entity.GetIndexes(), index =>
            index.Properties.Single().Name == "TraceId");
        Assert.Contains(
            "20260917012452_AddLlmInteractionTraceability",
            context.Database.GetMigrations());
    }

    [Fact]
    public void ConversationMessageModel_TraceIdIsNullableColumn()
    {
        using OpenAgentDbContext context = CreateModelOnlyContext();

        IEntityType entity = Assert.IsAssignableFrom<IEntityType>(
            context.Model.FindEntityType("OpenAgent.Framework.Entities.ConversationMessageEntity"));
        IProperty property = Assert.IsAssignableFrom<IProperty>(entity.FindProperty("TraceId"));

        Assert.True(property.IsNullable);
        Assert.Equal(256, property.GetMaxLength());
    }

    private static OpenAgentDbContext CreateModelOnlyContext()
    {
        var options = new DbContextOptionsBuilder<OpenAgentDbContext>()
            // This test only inspects EF metadata; it never opens a database connection.
            .UseNpgsql("Host=unit-test;Database=model-only;Username=model;Password=model")
            .Options;
        return new OpenAgentDbContext(options);
    }
}
