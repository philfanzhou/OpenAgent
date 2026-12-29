using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Xunit;

namespace OpenAgent.Router.Tests.Integration;

/// <summary>Router SSE 空闲超时与心跳保活：独立测试类，与其余 Router 集成用例并行执行。</summary>
public sealed class RouterHostSseIdleTimeoutTests : IClassFixture<RouterHostFixture>
{
    private readonly RouterHostFixture _fixture;

    public RouterHostSseIdleTimeoutTests(RouterHostFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Chat_SseIdleTimeoutReleasesQuietUpstreamAndAllowsHeartbeats()
    {
        await using TestEngineHost idleEngine = new("idle-engine");
        await using TestEngineHost heartbeatEngine = new("heartbeat-engine", sendHeartbeats: true);
        await Task.WhenAll(idleEngine.StartAsync(), heartbeatEngine.StartAsync());
        Dictionary<string, string?> settings = new() { ["RouterSettings:Routing:StreamingIdleTimeoutSeconds"] = "16" };
        using RouterApplicationFactory idleRouter = _fixture.CreateFactory(idleEngine.Endpoint, settings: settings);
        using RouterApplicationFactory heartbeatRouter = _fixture.CreateFactory(heartbeatEngine.Endpoint, settings: settings);
        using HttpClient idleClient = idleRouter.CreateClient();
        using HttpClient heartbeatClient = heartbeatRouter.CreateClient();
        using HttpRequestMessage idleRequest = CreateChatRequest("idle", "/api/v1/agent/chat/sse");
        using HttpRequestMessage heartbeatRequest = CreateChatRequest("heartbeats", "/api/v1/agent/chat/sse");
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(36));
        Task<HttpResponseMessage> heartbeatResponse = heartbeatClient.SendAsync(heartbeatRequest, deadline.Token);
        using HttpResponseMessage idleResponse = await idleClient.SendAsync(idleRequest,
            HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        await using Stream idleStream = await idleResponse.Content.ReadAsStreamAsync(deadline.Token);
        using StreamReader idleReader = new(idleStream);
        Assert.Equal("event: token", await idleReader.ReadLineAsync(deadline.Token));
        await idleEngine.WaitForSseCancellationAsync(deadline.Token);

        using HttpResponseMessage completed = await heartbeatResponse;
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        Assert.Contains("event: done", await completed.Content.ReadAsStringAsync(deadline.Token));
    }

    private static HttpRequestMessage CreateChatRequest(
        string message,
        string path = "/api/v1/agent/chat")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(new { message })
        };
        AddAuthentication(request);
        request.Headers.Add("X-Agent-Id", "default");
        return request;
    }

    private static void AddAuthentication(HttpRequestMessage request)
    {
        string credentials = Convert.ToBase64String(
            Encoding.UTF8.GetBytes("admin:admin"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }
}
