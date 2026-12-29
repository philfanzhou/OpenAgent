using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace OpenAgent.Router.Tests.Integration;

public sealed class RouterHostFixture : IAsyncLifetime
{
    public TestEngineHost PrimaryEngine { get; } = new("primary-engine");

    public Task InitializeAsync() => PrimaryEngine.StartAsync();

    public Task DisposeAsync() => PrimaryEngine.DisposeAsync().AsTask();

    internal RouterApplicationFactory CreateFactory(
        string? engineEndpoint = null,
        int requestsPerSecond = 100,
        int burstCapacity = 200,
        IReadOnlyDictionary<string, string?>? settings = null,
        string? environment = null) =>
        new(
            engineEndpoint ?? PrimaryEngine.Endpoint,
            requestsPerSecond,
            burstCapacity,
            settings,
            environment);
}

internal sealed class RouterApplicationFactory(
    string engineEndpoint,
    int requestsPerSecond,
    int burstCapacity,
    IReadOnlyDictionary<string, string?>? settings = null,
    string? environment = null) : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment ?? Environments.Development);
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Authentication:Mode"] = "Basic",
                ["Authentication:AllowDevelopmentAnonymous"] = "false",
                ["Authentication:DevelopmentTenantId"] = "tenant-1",
                ["RouterSettings:IntentRecognition:Enabled"] = "false",
                ["RouterSettings:IntentRecognition:FallbackAgentId"] = "default",
                ["RouterSettings:Routing:EngineEndpoint"] = engineEndpoint,
                ["RouterSettings:RateLimiting:RequestsPerSecond"] = requestsPerSecond.ToString(),
                ["RouterSettings:RateLimiting:BurstCapacity"] = burstCapacity.ToString()
            });
            if (settings is not null)
                configuration.AddInMemoryCollection(settings);
        });
    }
}

public sealed class TestEngineHost(
    string responseName,
    bool sendHeartbeats = false,
    Func<string, bool>? conversationExists = null) : IAsyncDisposable
{
    private static readonly byte[] DownloadBytes = [0x00, 0x01, 0x7f, 0x80, 0xfe, 0xff];
    private readonly TaskCompletionSource<bool> _sseCanceled = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private WebApplication? _application;
    private int _chatRequestCount;

    public string Endpoint { get; private set; } = string.Empty;

    public int ChatRequestCount => Volatile.Read(ref _chatRequestCount);

    public string? LastUserId { get; private set; }

    public string? LastTenantId { get; private set; }

    public string? LastAuthorization { get; private set; }

    public string? LastRoleAccessMethod { get; private set; }

    public string? LastRoleAccessPath { get; private set; }

    public string? LastRoleAccessAuthorization { get; private set; }

    public string? LastCatalogTenantId { get; private set; }

    public string? UploadedFileName { get; private set; }

    public string? UploadedContentType { get; private set; }

    public string? CreatedConversationBody { get; private set; }

    public byte[]? UploadedBytes { get; private set; }

    public static ReadOnlyMemory<byte> ExpectedDownloadBytes => DownloadBytes;

    public async Task StartAsync()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production
        });
        builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 256L * 1024 * 1024)
            .UseUrls("http://127.0.0.1:0");
        WebApplication application = builder.Build();

        application.MapGet("/ready", () => Results.Ok());
        application.MapGet("/api/v1/agent/models", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { models = new[] { new { id = "example", name = "Example", modelId = "model", contextTokens = 8192 } } });
        });
        application.MapGet("/api/v1/agent/agents", (HttpContext context) =>
        {
            LastCatalogTenantId = context.Request.Headers["X-Tenant-Id"].FirstOrDefault();
            LastAuthorization = context.Request.Headers.Authorization.FirstOrDefault();
            return Results.Json(new[]
            {
                new { agentId = "default", name = "Default", description = "Test agent" }
            });
        });
        application.MapPost("/api/v1/agent/chat", async context =>
        {
            Interlocked.Increment(ref _chatRequestCount);
            LastUserId = context.Request.Headers["X-User-Id"].FirstOrDefault();
            LastTenantId = context.Request.Headers["X-Tenant-Id"].FirstOrDefault();
            LastAuthorization = context.Request.Headers.Authorization.FirstOrDefault();
            context.Response.ContentType = "application/json";
            context.Response.Headers.CacheControl = "public, max-age=60";
            await context.Response.WriteAsync(
                $$"""{"message":"{{responseName}}"}""",
                context.RequestAborted).ConfigureAwait(false);
        });
        application.MapPost("/api/v1/agent/chat/sse", async context =>
        {
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
            await context.Response.WriteAsync(
                "event: token\ndata: first\n\n",
                context.RequestAborted).ConfigureAwait(false);
            await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
            if (sendHeartbeats)
            {
                for (int heartbeat = 0; heartbeat < 4; heartbeat++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), context.RequestAborted).ConfigureAwait(false);
                    await context.Response.WriteAsync(": heartbeat\n\n", context.RequestAborted).ConfigureAwait(false);
                    await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
                }
                await context.Response.WriteAsync("event: done\ndata: {}\n\n", context.RequestAborted).ConfigureAwait(false);
                return;
            }
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                _sseCanceled.TrySetResult(true);
            }
        });
        application.MapPost("/api/v1/agent/chat/stream", context =>
        {
            // 模拟 Engine 准入拒绝：队列已满，在流开始之前就返回 429。
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = "1";
            return context.Response.WriteAsJsonAsync(new
            {
                type = "https://error.agent.com/runtime-queue-full",
                title = "RuntimeQueueFull",
                status = StatusCodes.Status429TooManyRequests,
                detail = "Runtime capacity is busy. Retry after the indicated delay.",
                traceId = "trace-queue-full",
                errorCode = 8201,
                retryAfterSeconds = 1,
            }, context.RequestAborted);
        });
        // Accept any downstream method under an isolated prefix. Only the Router can reject the verb.
        application.Map("/workspace", branch => branch.Run(async context =>
        {
            HttpRequest request = context.Request;
            using var reader = new StreamReader(request.Body);
            string body = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
            await context.Response.WriteAsJsonAsync(new
            {
                method = request.Method,
                path = request.Path.Value + request.QueryString.Value,
                hasCredentials = request.Headers.Authorization.ToString().StartsWith("Basic ", StringComparison.Ordinal),
                body
            }, context.RequestAborted).ConfigureAwait(false);
        }));
        application.MapGet("/api/v1/admin/llm", () => Results.NoContent());
        application.MapMethods("/api/v1/agent/conversations/{id}/approvals/{**path}",
            ["GET", "POST"], () => Results.NoContent());
        application.MapGet("/api/v1/agent/provider/conversations/{id}", (string id) =>
            conversationExists?.Invoke(id) == true ? Results.NoContent() : Results.NotFound());
        application.MapPost("/api/v1/agent/tasks/{turnId}/stop", (string conversationId) => Results.Text(responseName));
        application.MapPost("/api/v1/agent/conversations/{id}/cancel", () => Results.Text(responseName));
        application.MapGet("/api/v1/agent/conversations/{id}/stream", () => Results.Text(responseName));
        application.MapGet("/api/v1/agent/conversations", () => Results.Json(Array.Empty<object>()));
        application.MapPost("/api/v1/agent/conversations", async context =>
        {
            using StreamReader reader = new(context.Request.Body);
            CreatedConversationBody = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
            context.Response.StatusCode = StatusCodes.Status201Created;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsJsonAsync(new
            {
                conversationId = "created-1",
                tenantId = "tenant-1",
                userId = "user-1",
                agentId = "agent-1",
                status = 0,
                title = "from engine"
            }, context.RequestAborted).ConfigureAwait(false);
        });
        application.MapPost("/api/v1/agent/files", async context =>
        {
            IFormCollection form = await context.Request.ReadFormAsync(
                context.RequestAborted).ConfigureAwait(false);
            IFormFile file = Assert.Single(form.Files);
            UploadedFileName = file.FileName;
            UploadedContentType = file.ContentType;
            await using var content = new MemoryStream();
            await file.CopyToAsync(content, context.RequestAborted).ConfigureAwait(false);
            UploadedBytes = content.ToArray();
            context.Response.StatusCode = StatusCodes.Status201Created;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(
                "{\"fileId\":\"file-1\"}",
                context.RequestAborted).ConfigureAwait(false);
        });
        bool revoked = false;
        application.MapPost("/api/v1/agent/files/file-1/share", () =>
        {
            revoked = false;
            return Results.Json(new { shareId = "s1", url = "/api/v1/share/0123456789abcdef0123456789abcdef" });
        });
        application.MapGet("/api/v1/agent/files/catalog", (string source) =>
            Results.Json(new { source, status = revoked ? "revoked" : "active" }));
        application.MapDelete("/api/v1/agent/files/shares/s1", () =>
        {
            revoked = true;
            return Results.NoContent();
        });
        application.MapGet("/api/v1/share/0123456789abcdef0123456789abcdef", () =>
            revoked ? Results.NotFound() : Results.Ok());
        application.MapDelete("/api/v1/agent/files/shares/share-1", () => Results.NoContent());
        application.MapGet("/api/v1/share/12345678123456781234567812345678", (HttpContext context) =>
        {
            if (context.Request.QueryString.HasValue || context.Request.Headers.ContainsKey("Authorization")
                || context.Request.Headers.ContainsKey("Cookie") || context.Request.Headers.ContainsKey("X-Conversation-Id"))
                return Results.BadRequest();
            return Results.File(DownloadBytes, "application/octet-stream", "shared.bin");
        });
        application.MapGet("/api/v1/agent/files/file-1/download", async context =>
        {
            context.Response.ContentType = "application/octet-stream";
            context.Response.Headers.ContentDisposition = "attachment; filename=payload.bin";
            await context.Response.Body.WriteAsync(
                DownloadBytes,
                context.RequestAborted).ConfigureAwait(false);
        });

        application.MapMethods("/api/v1/admin/role-access/{**path}",
            [HttpMethods.Get, HttpMethods.Post, HttpMethods.Put, HttpMethods.Delete], context =>
            {
                LastRoleAccessMethod = context.Request.Method;
                LastRoleAccessPath = context.Request.Path.Value;
                LastRoleAccessAuthorization = context.Request.Headers.Authorization.FirstOrDefault();
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return Task.CompletedTask;
            });

        await application.StartAsync().ConfigureAwait(false);
        IServer server = application.Services.GetRequiredService<IServer>();
        Endpoint = server.Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        _application = application;
    }

    public Task WaitForSseCancellationAsync(CancellationToken cancellationToken) =>
        _sseCanceled.Task.WaitAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (_application == null)
        {
            return;
        }

        await _application.StopAsync().ConfigureAwait(false);
        await _application.DisposeAsync().ConfigureAwait(false);
    }
}
