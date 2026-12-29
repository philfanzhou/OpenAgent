using OpenAgent.Engine.Hosting;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenAgent.Engine.Hosting.Errors;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public class AgentExceptionHandlerMiddlewareTests
{
    [Theory]
    [InlineData(OpenAgent.Contracts.Requests.AgentErrorCode.RuntimeQueueFull, 429)]
    [InlineData(OpenAgent.Contracts.Requests.AgentErrorCode.RuntimeQueueTimeout, 503)]
    public async Task InvokeAsync_AdmissionFailure_WritesStatusAndRetryInformation(OpenAgent.Contracts.Requests.AgentErrorCode code, int status)
    {
        DefaultHttpContext context = new();
        context.Request.Path = "/api/v1/agent/chat/stream";
        context.Response.Body = new MemoryStream();
        AgentExceptionHandlerMiddleware middleware = CreateMiddleware(_ => throw new OpenAgent.Contracts.Runtime.RuntimeAdmissionException(code, "busy", 3));
        await middleware.InvokeAsync(context);
        Assert.Equal(status, context.Response.StatusCode);
        Assert.Equal("3", context.Response.Headers.RetryAfter);
        context.Response.Body.Position = 0;
        string body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.Contains("\"retryAfterSeconds\":3", body);
        Assert.DoesNotContain("event:", body);
    }

    [Fact]
    public async Task InvokeAsync_StreamEndpointThrowsBeforeResponseStarts_WritesProblemDetails()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/v1/agent/chat/stream";
        context.Response.Body = new MemoryStream();

        var middleware = CreateMiddleware(_ => throw new InvalidOperationException("boom"));

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        Assert.Equal("application/problem+json", context.Response.ContentType);

        context.Response.Body.Seek(0, SeekOrigin.Begin);
        var payload = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.Contains("\"status\":500", payload);
        Assert.Contains("internal-error", payload);
    }

    [Fact]
    public async Task InvokeAsync_StreamEndpointRequestAborted_DoesNotWriteResponse()
    {
        using var aborted = new CancellationTokenSource();
        aborted.Cancel();

        var context = new DefaultHttpContext();
        context.Request.Path = "/api/v1/agent/chat/stream";
        context.Response.Body = new MemoryStream();
        context.RequestAborted = aborted.Token;

        var middleware = CreateMiddleware(_ => throw new InvalidOperationException("boom"));

        await middleware.InvokeAsync(context);

        context.Response.Body.Seek(0, SeekOrigin.Begin);
        var payload = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.DoesNotContain("event: error", payload);
        Assert.DoesNotContain("event: done", payload);
    }

    [Fact]
    public async Task InvokeAsync_ClientAbortCancellation_SwallowsWithoutErrorResponse()
    {
        // 用户停止生成触发 OperationCanceledException + RequestAborted：
        // 属正常取消，不应改写状态码、不写错误载荷、不再抛出。
        using var aborted = new CancellationTokenSource();
        aborted.Cancel();

        var context = new DefaultHttpContext();
        context.Request.Path = "/api/v1/agent/chat/stream";
        context.Response.Body = new MemoryStream();
        context.RequestAborted = aborted.Token;

        var middleware = CreateMiddleware(
            _ => throw new OperationCanceledException(aborted.Token));

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        var payload = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.Empty(payload);
    }

    [Fact]
    public async Task InvokeAsync_EndpointThrows_WritesProblemDetailsWithUnifiedExtensions()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/chat";
        context.Response.Body = new MemoryStream();

        var middleware = CreateMiddleware(_ => throw new InvalidOperationException("boom"));

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        Assert.Equal("application/problem+json", context.Response.ContentType);

        context.Response.Body.Seek(0, SeekOrigin.Begin);
        var payload = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.Contains("\"status\":500", payload);
        Assert.Contains("internal-error", payload);
        Assert.Contains("\"traceId\"", payload);
        Assert.Contains("\"timestamp\"", payload);
    }

    [Fact]
    public async Task InvokeAsync_BadHttpRequestException_Returns400ProblemDetails()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/v1/agent/chat";
        context.Response.Body = new MemoryStream();

        var middleware = CreateMiddleware(_ => throw new BadHttpRequestException(
            "Failed to read parameter \"ChatRequest request\" from the request body as JSON."));

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.Equal("application/problem+json", context.Response.ContentType);
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        var payload = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.Contains("invalid-request", payload);
        Assert.Contains("\"errorCode\":8001", payload);
        // instance 按 RFC 7807 语义携带请求路径，而非异常文本。
        Assert.Contains("\"instance\":\"/api/v1/agent/chat\"", payload);
    }

    [Theory]
    [InlineData("/api/v1/share/{token}", "/api/v1/share/{token}")]
    [InlineData(null, "unmatched")]
    public async Task InvokeAsync_LogsOnlyRouteAndRedactsShareInstance(string? template, string expectedRoute)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/v1/share/private-token";
        context.Request.Method = "GET\r\n";
        context.Request.Headers["X-Trace-Id"] = "share_trace-1";
        context.Response.Body = new MemoryStream();
        if (template != null)
        {
            context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(template),
                0, EndpointMetadataCollection.Empty, "share"));
        }

        using var provider = new SseToolStreamingTests.CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(builder => builder.AddProvider(provider));
        var middleware = CreateMiddleware(_ => throw new InvalidOperationException("boom"),
            factory.CreateLogger<AgentExceptionHandlerMiddleware>());
        await middleware.InvokeAsync(context);

        string message = Assert.Single(provider.Logs).Message;
        Assert.Contains(expectedRoute, message);
        Assert.Contains("share_trace-1", message);
        Assert.DoesNotContain("\r", message);
        Assert.DoesNotContain("\n", message);
        Assert.DoesNotContain("private-token", message);
        context.Response.Body.Position = 0;
        string body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.Contains("\"instance\":\"/api/v1/share\"", body);
        Assert.DoesNotContain("private-token", body);
    }

    [Fact]
    public async Task InvokeAsync_AgentException_InstanceCarriesRequestPathNotMessage()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/v1/agent/files/missing";
        context.Response.Body = new MemoryStream();

        var middleware = CreateMiddleware(_ => throw new OpenAgent.Contracts.Security.AgentException(
            OpenAgent.Contracts.Requests.AgentErrorCode.NotFound, "File 'missing' was not found."));

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        var payload = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.Contains("\"instance\":\"/api/v1/agent/files/missing\"", payload);
        // 详情文本只出现在 detail，不再复制进 instance。
        Assert.Equal(2, payload.Split("was not found").Length);
    }

    [Fact]
    public async Task InvokeAsync_InternalError_InstanceIsRequestPathWithoutExceptionText()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/chat";
        context.Response.Body = new MemoryStream();

        var middleware = CreateMiddleware(_ => throw new InvalidOperationException("boom"));

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        var payload = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.Contains("\"instance\":\"/chat\"", payload);
        // 非 Development 环境不携带堆栈/异常类型等诊断文本。
        Assert.DoesNotContain("InvalidOperationException", payload);
        Assert.DoesNotContain("at ", payload);
    }

    [Theory]
    [InlineData(OpenAgent.Contracts.Requests.AgentErrorCode.TenantMismatch, "tenant-mismatch")]
    [InlineData(OpenAgent.Contracts.Requests.AgentErrorCode.TenantNotFound, "tenant-not-found")]
    public async Task InvokeAsync_TenantDenied_ReturnsForbiddenWithErrorCode(
        OpenAgent.Contracts.Requests.AgentErrorCode code, string symbolicCode)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/chat";
        context.Response.Body = new MemoryStream();

        var middleware = CreateMiddleware(_ => throw new OpenAgent.Contracts.Security.AgentException(
            code, "tenant access denied"));

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        var payload = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.Contains($"\"errorCode\":{(int)code}", payload);
        Assert.Contains(symbolicCode, payload);
    }

    [Fact]
    public async Task InvokeAsync_ProviderRateLimit_Preserves429Status()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/v1/agent/chat/stream";
        context.Response.Body = new MemoryStream();

        var middleware = CreateMiddleware(_ => throw new HttpRequestException(
            "provider rate limit",
            inner: null,
            statusCode: HttpStatusCode.TooManyRequests));

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status429TooManyRequests, context.Response.StatusCode);
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        var payload = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.Contains("ProviderRateLimited", payload);
    }

    [Fact]
    public async Task InvokeAsync_ResponseAlreadyStarted_RethrowsException()
    {
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpResponseFeature>(new StartedResponseFeature());
        context.Request.Path = "/chat";

        var middleware = CreateMiddleware(_ => throw new InvalidOperationException("boom"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => middleware.InvokeAsync(context));
    }

    [Fact]
    public async Task InvokeAsync_NoException_CallsNextAndPassesThrough()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/chat";

        var nextCalled = false;
        var middleware = CreateMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    private static AgentExceptionHandlerMiddleware CreateMiddleware(RequestDelegate next,
        ILogger<AgentExceptionHandlerMiddleware>? logger = null)
    {
        var options = Options.Create(new AgentExceptionHandlingOptions());
        return new AgentExceptionHandlerMiddleware(
            next,
            logger ?? NullLogger<AgentExceptionHandlerMiddleware>.Instance,
            new AgentExceptionMapper(options),
            options);
    }

    /// <summary>
    /// Simulates a response that has already started, forcing the rethrow branch.
    /// </summary>
    private sealed class StartedResponseFeature : HttpResponseFeature
    {
        public override bool HasStarted => true;
    }
}
