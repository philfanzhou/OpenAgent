using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Host.Endpoints.Files;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Hosting;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public sealed class FileDownloadEndpointTests
{
    private const string Download = "/api/v1/agent/files/f/download?conversationId=c";
    private const string Share = "/api/v1/share/token";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(Download, true, true)]
    [InlineData(Share, true, true)]
    [InlineData("/api/v1/agent/files/f/content?conversationId=c", false, true)]
    [InlineData("/api/v1/agent/files/object?path=report.txt", false, false)]
    public async Task Download_SendsFirstChunkBeforeReadingRemainder(string path, bool attachment, bool knownLength)
    {
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await StartAsync(async (destination, ct) =>
        {
            await destination.WriteAsync("ab"u8.ToArray(), ct);
            await destination.FlushAsync(ct);
            await resume.Task.WaitAsync(Timeout, ct);
            await destination.WriteAsync("cd"u8.ToArray(), ct);
        });
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()), Timeout = Timeout };
        using var response = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(knownLength ? 4L : (long?)null, response.Content.Headers.ContentLength);
        Assert.Equal(attachment ? "attachment" : null, response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal(attachment ? "report.txt" : null, response.Content.Headers.ContentDisposition?.FileNameStar);
        await using Stream body = await response.Content.ReadAsStreamAsync();
        byte[] buffer = new byte[2];
        await body.ReadExactlyAsync(buffer).AsTask().WaitAsync(Timeout);
        Assert.Equal("ab"u8.ToArray(), buffer);
        resume.SetResult();
        await body.ReadExactlyAsync(buffer).AsTask().WaitAsync(Timeout);
        Assert.Equal("cd"u8.ToArray(), buffer);
    }

    [Theory]
    [InlineData(Download)]
    [InlineData(Share)]
    public async Task Download_ObjectRejectedBeforeFirstWrite_ReturnsProblemWithoutAttachmentHeaders(string path)
    {
        await using var app = await StartAsync((_, _) => throw new AgentException(AgentErrorCode.InvalidRequest, "oversized"));
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Null(response.Content.Headers.ContentDisposition);
        string body = await response.Content.ReadAsStringAsync();
        Assert.Contains("oversized", body);
        if (path == Share)
        {
            Assert.DoesNotContain(Share, body);
            Assert.True(response.Headers.CacheControl?.NoStore);
        }
    }

    [Fact]
    public async Task Share_UnknownOrSpentToken_ReturnsEmptyNotFound()
    {
        await using var app = await StartAsync((_, _) => throw new InvalidOperationException());
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var response = await client.GetAsync("/api/v1/share/spent");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Download_StorageFailureAfterFirstChunk_InterruptsBodyWithoutAppendingAnError()
    {
        var fail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await StartAsync(async (destination, ct) =>
        {
            await destination.WriteAsync("ab"u8.ToArray(), ct);
            await destination.FlushAsync(ct);
            await fail.Task.WaitAsync(Timeout, ct);
            throw new IOException("storage failed");
        });
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()), Timeout = Timeout };
        using var response = await client.GetAsync(Download, HttpCompletionOption.ResponseHeadersRead);
        await using Stream body = await response.Content.ReadAsStreamAsync();
        byte[] buffer = new byte[2];
        await body.ReadExactlyAsync(buffer).AsTask().WaitAsync(Timeout);
        Assert.Equal("ab"u8.ToArray(), buffer);
        fail.SetResult();
        await Assert.ThrowsAnyAsync<IOException>(() => body.ReadAsync(buffer).AsTask().WaitAsync(Timeout));
    }

    [Fact]
    public async Task Download_ClientDisconnect_CancelsStorageCopy()
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await StartAsync(async (destination, ct) =>
        {
            using var registration = ct.Register(() => cancelled.TrySetResult());
            await destination.WriteAsync("ab"u8.ToArray(), ct);
            await destination.FlushAsync(ct);
            await Task.Delay(Timeout, ct);
        });
        using var client = new HttpClient(new SocketsHttpHandler { MaxResponseDrainSize = 0 })
        {
            BaseAddress = new Uri(app.Urls.Single()), Timeout = Timeout
        };
        using var response = await client.GetAsync(Share, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        response.Dispose();
        await cancelled.Task.WaitAsync(Timeout);
    }

    private static async Task<WebApplication> StartAsync(Func<Stream, CancellationToken, Task> copy)
    {
        var files = new Mock<IFileAssetService>(MockBehavior.Strict);
        files.Setup(f => f.PrepareDownloadAsync("f", It.Is<FileAssetScope>(s =>
            s.TenantId == "t" && s.UserId == "u" && s.ConversationId == "c"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new FileDownload("report.txt", "text/plain", 4, copy));
        files.Setup(f => f.CopyObjectToAsync("report.txt", It.Is<FileAssetScope>(s => s.TenantId == "t"),
                It.IsAny<Stream>(), It.IsAny<CancellationToken>(), null))
            .Returns((string _, FileAssetScope _, Stream destination, CancellationToken ct, long? _) => copy(destination, ct));
        var shares = new Mock<IFileShareService>(MockBehavior.Strict);
        shares.Setup(s => s.RedeemAsync("token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new FileDownload("report.txt", "text/plain", 4, copy));
        shares.Setup(s => s.RedeemAsync("spent", It.IsAny<CancellationToken>())).ReturnsAsync((FileDownload?)null);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(files.Object);
        builder.Services.AddSingleton(shares.Object);
        builder.Services.AddAgentErrorHandling();
        var app = builder.Build();
        app.UseAgentErrorHandling();
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/api/v1/agent"))
            {
                context.Features.Set(new AgentRequestFeature("trace", new AgentUserContext
                {
                    TenantId = "t", UserId = "u", IsAuthenticated = true
                }));
            }
            await next(context);
        });
        app.MapGroup("/api/v1/agent").MapFileAssets();
        app.MapFileShareDownloads();
        await app.StartAsync();
        return app;
    }
}
