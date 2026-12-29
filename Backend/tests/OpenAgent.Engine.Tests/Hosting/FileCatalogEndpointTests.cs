using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Host.Endpoints.Files;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Hosting;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public sealed class FileCatalogEndpointTests
{
    [Theory]
    [InlineData("t", "u", "b", true, HttpStatusCode.OK)]
    [InlineData("t", "u", null, true, HttpStatusCode.OK)]
    [InlineData("t", "u", "private", true, HttpStatusCode.NotFound)]
    [InlineData("t", "other", "b", true, HttpStatusCode.NotFound)]
    [InlineData("other", "u", "b", true, HttpStatusCode.NotFound)]
    [InlineData("t", "u", "b", false, HttpStatusCode.ServiceUnavailable)]
    public async Task ReferenceAsync_ValidatesScopeBeforeWriting(string tenant, string user, string? target,
        bool ready, HttpStatusCode expected)
    {
        FileAsset asset = new()
        {
            FileId = "f", TenantId = tenant, OwnerUserId = user, Source = FileAssetSource.UserUpload,
            FileName = "report.txt", MediaType = "text/plain", Length = 2, Sha256 = "sha",
            ObjectKey = $"root/tenants/{FileObjectTenantScope.CreatePartition(tenant)}/file",
            CreatedAt = DateTimeOffset.UtcNow, State = ready ? FileAssetState.Ready : FileAssetState.Failed
        };
        var files = new Mock<IFileAssetService>();
        var catalog = new Mock<IFileCatalog>();
        var references = new HashSet<string> { "a" };
        files.Setup(f => f.GetAsync("f", It.IsAny<FileAssetScope>(), It.IsAny<CancellationToken>())).ReturnsAsync(asset);
        files.Setup(f => f.ReadPreviewAsync(asset.ObjectKey, It.IsAny<FileAssetScope>(), 512 * 1024, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new byte[] { 1 });
        files.Setup(f => f.CopyObjectToAsync(asset.ObjectKey, It.IsAny<FileAssetScope>(), It.IsAny<Stream>(),
                It.IsAny<CancellationToken>(), asset.Length))
            .Returns((string _, FileAssetScope _, Stream destination, CancellationToken ct, long? _) =>
                destination.WriteAsync(new byte[] { 1, 2 }, ct).AsTask());
        catalog.Setup(c => c.OwnsConversationAsync(It.Is<FileAssetScope>(s =>
            s.UserId == "u" && s.TenantId == "t" && s.ConversationId == "b"), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        files.Setup(f => f.EnsureReferencesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<FileAssetScope>(),
                It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<string>, FileAssetScope, CancellationToken>((ids, scope, _) =>
            {
                Assert.Equal("f", Assert.Single(ids));
                references.Add(scope.ConversationId!);
            }).Returns(Task.CompletedTask);
        files.Setup(f => f.GetReferencedAsync("f", It.Is<FileAssetScope>(s => references.Contains(s.ConversationId!)),
            It.IsAny<CancellationToken>())).ReturnsAsync(asset);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(files.Object);
        builder.Services.AddSingleton(catalog.Object);
        builder.Services.AddAgentErrorHandling();
        await using var app = builder.Build();
        app.UseAgentErrorHandling();
        app.Use(async (context, next) =>
        {
            context.Features.Set(new AgentRequestFeature("trace", new AgentUserContext
            {
                TenantId = "t", UserId = "u", IsAuthenticated = true
            }));
            await next(context);
        });
        app.MapGroup("/api/v1/agent").MapFileCatalog();
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        for (int i = 0; i < 2; i++)
        {
            using var response = await client.PostAsJsonAsync("/api/v1/agent/files/f/reference", new { conversationId = target });
            Assert.Equal(expected, response.StatusCode);
            Assert.DoesNotContain("objectKey", await response.Content.ReadAsStringAsync());
        }
        const string content = "/api/v1/agent/files/catalog/f/content";
        using var preview = await client.GetAsync(content + "?preview=true");
        if (tenant != "t" || user != "u" || !ready)
        {
            Assert.Equal(expected, preview.StatusCode);
            files.Verify(f => f.ReadPreviewAsync(It.IsAny<string>(), It.IsAny<FileAssetScope>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        else
        {
            Assert.Equal(new byte[] { 1 }, await preview.Content.ReadAsByteArrayAsync());
            Assert.Equal(new byte[] { 1, 2 }, await client.GetByteArrayAsync(content));
        }
        Assert.Contains("a", references);
        Assert.Equal(expected == HttpStatusCode.OK && target == "b" ? 2 : 1, references.Count);
    }
}
