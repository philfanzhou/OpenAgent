using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using OpenAgent.Application.Conversation.Store;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Host.Endpoints.Conversations;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Host.Streaming;
using OpenAgent.Engine.Hosting.Security;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public sealed class ConversationCreateEndpointTests
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private static readonly AgentSummary[] Agents =
    [
        new() { AgentId = "agent-1", Name = "One" },
        new() { AgentId = "agent-2", Name = "Two" },
    ];

    [Fact]
    public async Task Create_WithKnownAgent_Returns201OwnedEmptyConversation()
    {
        var store = new InMemoryConversationStore(CurrentUser());
        await using WebApplication app = await BuildAppAsync(store, claims: new Dictionary<string, string>());
        using HttpClient client = new() { BaseAddress = new Uri(app.Urls.Single()) };

        using HttpResponseMessage response = await client.PostAsJsonAsync("/api/v1/agent/conversations",
            new { agentId = "agent-1", title = "  报价分析  " });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        ConversationRecord created = JsonSerializer.Deserialize<ConversationRecord>(await response.Content.ReadAsStringAsync(), Json)!;
        Assert.Equal($"/api/v1/agent/conversations/{created.ConversationId}", response.Headers.Location?.OriginalString);
        Assert.Matches("^[A-Za-z0-9-]{36}$", created.ConversationId);
        Assert.Equal("tenant-1", created.TenantId);
        Assert.Equal("user-1", created.UserId);
        Assert.Equal("agent-1", created.AgentId);
        Assert.Equal("报价分析", created.Title);
        Assert.Equal(ConversationStatus.Completed, created.Status);
        Assert.Equal(0, created.MessageCount);
        Assert.Empty(created.Messages);
        ConversationRecord? stored = await store.GetRecordAsync("tenant-1", created.ConversationId);
        Assert.NotNull(stored);
        Assert.Equal(created.ConversationId, stored.ConversationId);
        Assert.Equal("agent-1", stored.AgentId);
        Assert.Equal("报价分析", stored.Title);
        Assert.Empty(stored.Messages);
    }

    [Fact]
    public async Task Create_WithoutTitle_LeavesTitleNullForFirstTurnToFill()
    {
        var store = new InMemoryConversationStore(CurrentUser());
        await using WebApplication app = await BuildAppAsync(store, claims: new Dictionary<string, string>());
        using HttpClient client = new() { BaseAddress = new Uri(app.Urls.Single()) };

        using HttpResponseMessage response = await client.PostAsJsonAsync("/api/v1/agent/conversations",
            new { agentId = "agent-1" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        ConversationRecord created = JsonSerializer.Deserialize<ConversationRecord>(await response.Content.ReadAsStringAsync(), Json)!;
        Assert.Null(created.Title);
    }

    [Theory]
    [InlineData(10, "1234567890ABCDEF", "1234567890")]
    [InlineData(3, "  中文😀标题  ", "中文")]
    [InlineData(4, "中文😀标题", "中文😀")]
    [InlineData(1, "😀标题", null)]
    [InlineData(0, "标题", null)]
    [InlineData(-1, "标题", null)]
    public async Task Create_WithLongTitle_TruncatesToStoreLimit(int limit, string title, string? expected)
    {
        var store = new InMemoryConversationStore(CurrentUser());
        await using WebApplication app = await BuildAppAsync(store, claims: new Dictionary<string, string>(), titleLimit: limit);
        using HttpClient client = new() { BaseAddress = new Uri(app.Urls.Single()) };

        using HttpResponseMessage response = await client.PostAsJsonAsync("/api/v1/agent/conversations",
            new { agentId = "agent-1", title });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        ConversationRecord created = JsonSerializer.Deserialize<ConversationRecord>(await response.Content.ReadAsStringAsync(), Json)!;
        Assert.Equal(expected, created.Title);
        Assert.Equal(expected, (await store.GetRecordAsync("tenant-1", created.ConversationId))!.Title);
    }

    [Theory]
    [InlineData("{\"agentId\":\"missing-agent\"}", HttpStatusCode.NotFound)]
    [InlineData("{\"title\":\"no agent\"}", HttpStatusCode.BadRequest)]
    [InlineData("{}", HttpStatusCode.BadRequest)]
    public async Task Create_WithUnknownOrMissingAgent_ReturnsProblemAndStoresNothing(string body, HttpStatusCode expected)
    {
        var store = new InMemoryConversationStore(CurrentUser());
        await using WebApplication app = await BuildAppAsync(store, claims: new Dictionary<string, string>());
        using HttpClient client = new() { BaseAddress = new Uri(app.Urls.Single()) };

        using HttpResponseMessage response = await client.PostAsync("/api/v1/agent/conversations",
            new StringContent(body, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Empty(await store.ListConversationsAsync("tenant-1", 0, 50));
    }

    [Theory]
    [InlineData("agent-1", HttpStatusCode.NotFound)] // 不能为绑定的 Agent（agent-2）之外的 Agent 建会话
    [InlineData(null, HttpStatusCode.Created)]     // 未指定时沿用绑定的 Agent
    public async Task Create_WithBoundAgentClaim_EnforcesDelegatedAgent(string? requested, HttpStatusCode expected)
    {
        var store = new InMemoryConversationStore(CurrentUser());
        await using WebApplication app = await BuildAppAsync(store, claims: new Dictionary<string, string> { ["oa.agent"] = "agent-2" });
        using HttpClient client = new() { BaseAddress = new Uri(app.Urls.Single()) };

        using HttpResponseMessage response = await client.PostAsJsonAsync("/api/v1/agent/conversations",
            new { agentId = requested });

        Assert.Equal(expected, response.StatusCode);
        IReadOnlyList<ConversationRecord> stored = await store.ListConversationsAsync("tenant-1", 0, 50);
        if (expected == HttpStatusCode.Created)
        {
            Assert.Equal("agent-2", Assert.Single(stored).AgentId);
        }
        else
        {
            Assert.Empty(stored);
            Assert.DoesNotContain("agent-1", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Create_WhenRoleOrAccessBoundaryDeniesAgent_Returns404(bool restricted)
    {
        var store = new InMemoryConversationStore(CurrentUser());
        Mock<IAgentAccessBoundary> boundary = new();
        boundary.Setup(value => value.Allows(It.IsAny<IAgentUserContext>(), It.IsAny<string>())).Returns(false);
        await using WebApplication app = await BuildAppAsync(store, claims: new Dictionary<string, string>(), boundary: restricted ? null : boundary.Object, restricted: restricted);
        using HttpClient client = new() { BaseAddress = new Uri(app.Urls.Single()) };

        using HttpResponseMessage response = await client.PostAsJsonAsync("/api/v1/agent/conversations",
            new { agentId = "agent-1" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(await store.ListConversationsAsync("tenant-1", 0, 50));
    }

    [Fact]
    public async Task Create_WhenStoreRejectsDuplicate_Returns409()
    {
        Mock<IConversationStore> store = new();
        store.Setup(value => value.CreateAsync(It.IsAny<ConversationRecord>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        await using WebApplication app = await BuildAppAsync(store.Object, claims: new Dictionary<string, string>());
        using HttpClient client = new() { BaseAddress = new Uri(app.Urls.Single()) };

        using HttpResponseMessage response = await client.PostAsJsonAsync("/api/v1/agent/conversations",
            new { agentId = "agent-1" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    private static ICurrentUserContext CurrentUser() =>
        Mock.Of<ICurrentUserContext>(c => c.UserId == "user-1" && c.TenantId == "tenant-1" && c.IsAuthenticated);

    private static async Task<WebApplication> BuildAppAsync(IConversationStore store,
        IReadOnlyDictionary<string, string> claims, IAgentAccessBoundary? boundary = null, int titleLimit = 50, bool restricted = false)
    {
        Mock<IAgentConfigProvider> config = new();
        config.Setup(value => value.ListAgentsAsync("tenant-1", It.IsAny<CancellationToken>())).ReturnsAsync(Agents);
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        Mock<IRoleAccessStore> roles = new();
        roles.Setup(r => r.FindDeniedAgentsAsync("tenant-1", null, It.IsAny<string[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string tenant, SsoIdentity? identity, string[] agents, CancellationToken ct) =>
                restricted ? agents : Array.Empty<string>());
        builder.Services.AddSingleton(roles.Object);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(config.Object);
        builder.Services.AddSingleton<IOptions<ConversationStoreOptions>>(
            Options.Create(new ConversationStoreOptions { TitleTruncateLength = titleLimit }));
        builder.Services.AddSingleton<ConversationRunRegistry>();
        builder.Services.AddSingleton(Mock.Of<OpenAgent.Contracts.Files.IFileAssetService>());
        if (boundary != null) builder.Services.AddSingleton(boundary);
        WebApplication app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Features.Set(new AgentRequestFeature("trace-create", new AgentUserContext
            {
                TenantId = "tenant-1", UserId = "user-1", IsAuthenticated = true, Claims = claims
            }));
            await next(context);
        });
        app.MapGroup("/api/v1/agent").MapConversations();
        await app.StartAsync();
        return app;
    }
}
