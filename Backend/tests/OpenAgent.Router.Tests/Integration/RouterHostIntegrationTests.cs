using System.Net;
using System.Text.Json;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace OpenAgent.Router.Tests.Integration;

public sealed class RouterHostIntegrationTests : IClassFixture<RouterHostFixture>
{
    private readonly RouterHostFixture _fixture;

    public RouterHostIntegrationTests(RouterHostFixture fixture)
    {
        _fixture = fixture;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadShare_ForwardsTokenWithoutUserCredentials(bool authenticated)
    {
        using RouterApplicationFactory factory = _fixture.CreateFactory();
        using HttpClient client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/share/12345678123456781234567812345678?extra=ignored");
        request.Headers.Add("X-Conversation-Id", "private-conversation");
        if (authenticated)
        {
            AddAuthentication(request);
            request.Headers.Add("Cookie", "session=test");
        }

        using HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(TestEngineHost.ExpectedDownloadBytes.ToArray(), await response.Content.ReadAsByteArrayAsync());
        Assert.Equal("shared.bin", response.Content.Headers.ContentDisposition?.FileName);
    }

    [Theory]
    [InlineData(false, HttpStatusCode.Unauthorized)]
    [InlineData(true, HttpStatusCode.NoContent)]
    public async Task RevokeShare_RequiresAuthentication(bool authenticated, HttpStatusCode expected)
    {
        using RouterApplicationFactory factory = _fixture.CreateFactory();
        using HttpClient client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/api/v1/agent/files/shares/share-1");
        if (authenticated) AddAuthentication(request);

        using HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task DownloadShare_EngineUnavailable_DoesNotEchoToken()
    {
        using RouterApplicationFactory factory = _fixture.CreateFactory("http://127.0.0.1:1");
        using HttpClient client = factory.CreateClient();
        const string token = "12345678123456781234567812345678";

        using HttpResponseMessage response = await client.GetAsync("/api/v1/share/" + token);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.DoesNotContain(token, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Health_DoesNotRequireAnAuthenticatedUser()
    {
        using RouterApplicationFactory factory = _fixture.CreateFactory();
        using HttpClient client = factory.CreateClient();
        using var response = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ChatModelCatalog_RequiresIdentityAndPreservesChoices()
    {
        using RouterApplicationFactory factory = _fixture.CreateFactory(environment: Environments.Production);
        using HttpClient client = factory.CreateClient();
        const string path = "/api/v1/agent/models";
        using HttpResponseMessage anonymous = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        using HttpRequestMessage request = new(HttpMethod.Get, path);
        AddAuthentication(request);
        using HttpResponseMessage response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("example", json.RootElement.GetProperty("models")[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task Chat_WithoutAuthentication_ReturnsUnauthorized()
    {
        using RouterApplicationFactory factory = _fixture.CreateFactory();
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            "/api/v1/agent/chat",
            new { message = "hello" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task CreateConversation_ForwardsBodyAndIdentityToEngine()
    {
        using RouterApplicationFactory factory = _fixture.CreateFactory();
        using HttpClient client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/agent/conversations")
        {
            Content = JsonContent.Create(new { agentId = "agent-1", title = "报价分析" })
        };
        AddAuthentication(request);

        using HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using JsonDocument created = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("created-1", created.RootElement.GetProperty("conversationId").GetString());
        Assert.StartsWith("Basic ", _fixture.PrimaryEngine.LastAuthorization, StringComparison.Ordinal);
        using JsonDocument forwarded = JsonDocument.Parse(_fixture.PrimaryEngine.CreatedConversationBody!);
        Assert.Equal("agent-1", forwarded.RootElement.GetProperty("agentId").GetString());
        Assert.Equal("报价分析", forwarded.RootElement.GetProperty("title").GetString());
    }

    [Fact]
    public async Task CreateConversation_WithoutAuthentication_ReturnsUnauthorized()
    {
        using RouterApplicationFactory factory = _fixture.CreateFactory();
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            "/api/v1/agent/conversations", new { agentId = "agent-1" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Chat_WithValidRequest_ForwardsIdentityAndRecordsSelection()
    {
        using RouterApplicationFactory factory = _fixture.CreateFactory();
        using HttpClient client = factory.CreateClient();
        using HttpRequestMessage request = CreateChatRequest("ordinary chat");

        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        string metrics = await client.GetStringAsync("/metrics");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("primary-engine", body, StringComparison.Ordinal);
        Assert.Equal(
            "default",
            Assert.Single(response.Headers.GetValues("X-OpenAgent-Selected-Agent-Id")));
        Assert.Null(_fixture.PrimaryEngine.LastUserId);
        Assert.Null(_fixture.PrimaryEngine.LastTenantId);
        Assert.StartsWith("Basic ", _fixture.PrimaryEngine.LastAuthorization, StringComparison.Ordinal);
        Assert.Contains("openagent_router_provider_selections_total", metrics, StringComparison.Ordinal);
        Assert.Contains("source=\"explicit\"", metrics, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Chat_DevelopmentTenantHeader_IsForwardedWithoutRouterInterpretation()
    {
        using RouterApplicationFactory factory = _fixture.CreateFactory();
        using HttpClient client = factory.CreateClient();
        using HttpRequestMessage request = CreateChatRequest("development tenant");
        request.Headers.Add("X-Tenant-Id", "development-tenant");

        using HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("development-tenant", _fixture.PrimaryEngine.LastTenantId);
        Assert.Null(_fixture.PrimaryEngine.LastCatalogTenantId);
    }

    [Fact]
    public async Task Chat_RepeatedQuery_UsesCacheThroughHttpPipeline()
    {
        int requestCount = _fixture.PrimaryEngine.ChatRequestCount;
        using RouterApplicationFactory factory = _fixture.CreateFactory();
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage first = await client.SendAsync(CreateChatRequest("cacheable query"));
        string firstBody = await first.Content.ReadAsStringAsync();
        using HttpResponseMessage second = await client.SendAsync(CreateChatRequest("cacheable query"));
        string secondBody = await second.Content.ReadAsStringAsync();
        string metrics = await client.GetStringAsync("/metrics");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(firstBody, secondBody);
        Assert.Equal(requestCount + 1, _fixture.PrimaryEngine.ChatRequestCount);
        Assert.Contains("cache=\"query\"", metrics, StringComparison.Ordinal);
        Assert.Contains("openagent_router_cache_hits_total", metrics, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Files_MultipartUploadAndBinaryDownload_PreservePayloads()
    {
        byte[] uploadBytes = [0x00, 0x10, 0x80, 0xff];
        using RouterApplicationFactory factory = _fixture.CreateFactory();
        using HttpClient client = factory.CreateClient();
        using HttpRequestMessage upload = new(HttpMethod.Post, "/api/v1/agent/files");
        AddAuthentication(upload);
        using var multipart = new MultipartFormDataContent();
        var file = new ByteArrayContent(uploadBytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        multipart.Add(file, "file", "payload.bin");
        upload.Content = multipart;

        using HttpResponseMessage uploadResponse = await client.SendAsync(upload);
        using HttpRequestMessage download = new(
            HttpMethod.Get,
            "/api/v1/agent/files/file-1/download");
        AddAuthentication(download);
        using HttpResponseMessage downloadResponse = await client.SendAsync(download);
        byte[] downloadBytes = await downloadResponse.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.Created, uploadResponse.StatusCode);
        Assert.Equal("payload.bin", _fixture.PrimaryEngine.UploadedFileName);
        Assert.Equal("application/octet-stream", _fixture.PrimaryEngine.UploadedContentType);
        Assert.Equal(uploadBytes, _fixture.PrimaryEngine.UploadedBytes);
        Assert.Equal(HttpStatusCode.OK, downloadResponse.StatusCode);
        Assert.Equal("application/octet-stream", downloadResponse.Content.Headers.ContentType?.MediaType);
        Assert.Equal(TestEngineHost.ExpectedDownloadBytes.ToArray(), downloadBytes);
    }

    [Theory]
    [InlineData("approve", HttpStatusCode.Unauthorized)]
    [InlineData("deny", HttpStatusCode.Unauthorized)]
    [InlineData("unknown", HttpStatusCode.NotFound)]
    public async Task Approval_AnonymousPost_OnlyMatchesKnownActions(string action, HttpStatusCode expected)
    {
        using RouterApplicationFactory factory = _fixture.CreateFactory();
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.PostAsync(
            $"/api/v1/agent/conversations/conversation-1/approvals/approval-1/{action}", null);

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task Files_ShareForwarding_RequiresOwnerAuthenticationExceptForPublicLink()
    {
        using RouterApplicationFactory factory = _fixture.CreateFactory();
        using HttpClient client = factory.CreateClient();
        const string revoke = "/api/v1/agent/files/shares/s1";
        using var anonymous = await client.DeleteAsync(revoke);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var create = new HttpRequestMessage(HttpMethod.Post, "/api/v1/agent/files/file-1/share");
        AddAuthentication(create);
        using var created = await client.SendAsync(create);
        created.EnsureSuccessStatusCode();
        var url = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString();
        using var download = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        using var remove = new HttpRequestMessage(HttpMethod.Delete, revoke);
        AddAuthentication(remove);
        using var removed = await client.SendAsync(remove);
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        using var list = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agent/files/catalog?source=shares");
        AddAuthentication(list);
        using var page = await client.SendAsync(list);
        Assert.Contains("revoked", await page.Content.ReadAsStringAsync());
        using var gone = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    [Fact]
    public async Task ConversationCompaction_IsUnavailable()
    {
        using RouterApplicationFactory factory = _fixture.CreateFactory();
        using HttpClient client = factory.CreateClient();
        using HttpRequestMessage request = new(
            HttpMethod.Post,
            "/api/v1/agent/conversations/conversation-1/compact");
        AddAuthentication(request);

        using HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Chat_SseClientCancellation_ReachesDownstream()
    {
        using RouterApplicationFactory factory = _fixture.CreateFactory();
        using HttpClient client = factory.CreateClient();
        using HttpRequestMessage request = CreateChatRequest(
            "stream response",
            "/api/v1/agent/chat/sse");
        using var requestCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using HttpResponseMessage response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            requestCancellation.Token);
        await using Stream stream = await response.Content.ReadAsStreamAsync(
            requestCancellation.Token);
        using var reader = new StreamReader(stream);
        Assert.Equal("event: token", await reader.ReadLineAsync(requestCancellation.Token));
        Assert.Equal("data: first", await reader.ReadLineAsync(requestCancellation.Token));

        requestCancellation.Cancel();
        response.Dispose();
        using var propagationTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await _fixture.PrimaryEngine.WaitForSseCancellationAsync(propagationTimeout.Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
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

    [Fact]
    public async Task RateLimiting_ConversationPollingUploadAndAnonymousUseIndependentBudgets()
    {
        Dictionary<string, string?> settings = new()
        {
            ["RouterSettings:RateLimiting:RequestsPerSecond"] = "0.001",
            ["RouterSettings:RateLimiting:Conversations:BurstCapacity"] = "4",
            ["RouterSettings:RateLimiting:Uploads:RequestsPerSecond"] = "0.001",
            ["RouterSettings:RateLimiting:Uploads:BurstCapacity"] = "1",
            ["RouterSettings:RateLimiting:Anonymous:RequestsPerSecond"] = "0.001",
            ["RouterSettings:RateLimiting:Anonymous:BurstCapacity"] = "1"
        };
        using RouterApplicationFactory factory = _fixture.CreateFactory(burstCapacity: 1, settings: settings);
        using HttpClient client = factory.CreateClient();
        for (int request = 0; request < 5; request++)
        {
            using HttpRequestMessage poll = new(HttpMethod.Get, "/api/v1/agent/conversations");
            AddAuthentication(poll);
            using HttpResponseMessage response = await client.SendAsync(poll);
            Assert.Equal(request < 4 ? HttpStatusCode.OK : HttpStatusCode.TooManyRequests, response.StatusCode);
        }

        using HttpRequestMessage upload = new(HttpMethod.Post, "/api/v1/agent/files");
        AddAuthentication(upload);
        using MultipartFormDataContent form = new();
        form.Add(new ByteArrayContent(new byte[31 * 1024 * 1024]), "file", "large.bin");
        upload.Content = form;
        using HttpResponseMessage uploaded = await client.SendAsync(upload);
        Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        using HttpRequestMessage extraUpload = new(HttpMethod.Post, "/api/v1/agent/files");
        AddAuthentication(extraUpload);
        using HttpResponseMessage limitedUpload = await client.SendAsync(extraUpload);
        Assert.Equal(HttpStatusCode.TooManyRequests, limitedUpload.StatusCode);

        using HttpResponseMessage unauthorized = await client.GetAsync("/api/v1/agent/conversations");
        using HttpResponseMessage limitedAnonymous = await client.GetAsync("/api/v1/agent/conversations");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, limitedAnonymous.StatusCode);
        Assert.NotNull(limitedAnonymous.Headers.RetryAfter);
        using HttpRequestMessage chat = CreateChatRequest("chat uses a separate budget");
        using HttpResponseMessage chatted = await client.SendAsync(chat);
        Assert.Equal(HttpStatusCode.OK, chatted.StatusCode);
    }

    [Fact]
    public async Task Chat_AfterSseClientCancellation_DownstreamNotQuarantined()
    {
        // 用户停止生成（客户端断开 SSE）是正常取消：一次断开不得把下游 Engine
        // 计为故障并隔离 30 秒（FailureThreshold=1），否则紧随其后的请求被 503，
        // 表现为“会话失败”。断开后立即再发一次普通对话必须成功。
        using RouterApplicationFactory factory = _fixture.CreateFactory();
        using HttpClient client = factory.CreateClient();

        using (HttpRequestMessage aborting = CreateChatRequest(
            "to be cancelled",
            "/api/v1/agent/chat/sse"))
        using (var requestCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            using HttpResponseMessage response = await client.SendAsync(
                aborting,
                HttpCompletionOption.ResponseHeadersRead,
                requestCancellation.Token);
            await using Stream stream = await response.Content.ReadAsStreamAsync(
                requestCancellation.Token);
            using var reader = new StreamReader(stream);
            await reader.ReadLineAsync(requestCancellation.Token);
            await reader.ReadLineAsync(requestCancellation.Token);

            requestCancellation.Cancel();
            response.Dispose();
            using var propagationTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _fixture.PrimaryEngine.WaitForSseCancellationAsync(propagationTimeout.Token);
        }

        using (HttpRequestMessage followup = CreateChatRequest("after cancellation"))
        using (HttpResponseMessage next = await client.SendAsync(followup))
        {
            string body = await next.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.OK, next.StatusCode);
            Assert.Contains("primary-engine", body, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("GET", "/api/v1/admin/role-access/configuration")]
    [InlineData("GET", "/api/v1/admin/role-access/users")]
    [InlineData("GET", "/api/v1/admin/role-access/users/match")]
    [InlineData("GET", "/api/v1/admin/role-access/users/summary")]
    [InlineData("POST", "/api/v1/admin/role-access/roles")]
    [InlineData("POST", "/api/v1/admin/role-access/invitations")]
    [InlineData("PUT", "/api/v1/admin/role-access/users/11111111-1111-1111-1111-111111111111")]
    [InlineData("DELETE", "/api/v1/admin/role-access/users/11111111-1111-1111-1111-111111111111")]
    [InlineData("PUT", "/api/v1/admin/role-access/invitations/11111111-1111-1111-1111-111111111111")]
    [InlineData("DELETE", "/api/v1/admin/role-access/invitations/11111111-1111-1111-1111-111111111111")]
    [InlineData("PUT", "/api/v1/admin/role-access/agents/default")]
    public async Task RoleAccess_EveryRoute_ReachesTheEngineOutsideDevelopment(string method, string path)
    {
        using RouterApplicationFactory factory = _fixture.CreateFactory(environment: Environments.Production);
        using HttpClient client = factory.CreateClient();
        using HttpRequestMessage request = new(new HttpMethod(method), path);
        AddAuthentication(request);

        using HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(path, _fixture.PrimaryEngine.LastRoleAccessPath);
        Assert.Equal(method, _fixture.PrimaryEngine.LastRoleAccessMethod);
        Assert.StartsWith("Basic ", _fixture.PrimaryEngine.LastRoleAccessAuthorization, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("GET", "/api/v1/agent/me")]
    [InlineData("GET", "/api/v1/agent/models")]
    [InlineData("GET", "/api/v1/agent/runtimes")]
    [InlineData("GET", "/api/v1/agent/health-report")]
    [InlineData("GET", "/api/v1/agent/tasks?take=25&state=waiting_approval&conversationId=c%262&before=10")]
    [InlineData("POST", "/api/v1/agent/tasks/turn-1/stop?conversationId=c")]
    [InlineData("GET", "/api/v1/agent/conversation-directory?keyword=a+%26+b&archived=false&favorite=true&cursor=abc%3D")]
    [InlineData("POST", "/api/v1/agent/conversation-directory", """{"conversationIds":["c"],"favorite":true}""")]
    [InlineData("POST", "/api/v1/agent/conversations/c/branches", """{"messageId":"m","operation":"branch","requestId":"r1"}""")]
    [InlineData("GET", "/api/v1/agent/conversations/c/approvals")]
    [InlineData("GET", "/api/v1/agent/conversations/c/approvals/a")]
    [InlineData("POST", "/api/v1/agent/conversations/c/approvals/a/approve")]
    [InlineData("POST", "/api/v1/agent/conversations/c/approvals/a/deny")]
    [InlineData("GET", "/api/v1/agent/files/catalog/file-1/content?preview=true")]
    [InlineData("POST", "/api/v1/agent/files/file-1/reference", """{"conversationId":"c"}""")]
    public async Task WorkspaceRoutes_Production_RequireIdentityAndForward(string method, string path, string? body = null)
    {
        using RouterApplicationFactory factory = _fixture.CreateFactory(
            _fixture.PrimaryEngine.Endpoint + "/workspace", environment: Environments.Production);
        using HttpClient client = factory.CreateClient();
        using HttpRequestMessage anonymous = new(new HttpMethod(method), path);
        using var denied = await client.SendAsync(anonymous);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        using HttpRequestMessage request = new(new HttpMethod(method), path);
        if (body != null)
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        AddAuthentication(request);
        using var forwarded = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, forwarded.StatusCode);
        JsonElement received = await forwarded.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(received.GetProperty("hasCredentials").GetBoolean());
        Assert.Equal(method, received.GetProperty("method").GetString());
        Assert.Equal(path, received.GetProperty("path").GetString());
        Assert.Equal(body ?? string.Empty, received.GetProperty("body").GetString());
    }

    [Theory]
    [InlineData("POST", "/api/v1/agent/models")]
    [InlineData("POST", "/api/v1/agent/tasks")]
    [InlineData("GET", "/api/v1/agent/tasks/turn-1/stop")]
    [InlineData("GET", "/api/v1/agent/conversations/c/branches")]
    [InlineData("GET", "/api/v1/agent/conversations/c/approvals/a/approve")]
    [InlineData("GET", "/api/v1/agent/conversations/c/approvals/a/deny")]
    public async Task WorkspaceRoutes_Production_RejectWrongMethod(string method, string path)
    {
        using RouterApplicationFactory factory = _fixture.CreateFactory(
            _fixture.PrimaryEngine.Endpoint + "/workspace", environment: Environments.Production);
        using HttpClient client = factory.CreateClient();
        using HttpRequestMessage request = new(new HttpMethod(method), path);
        AddAuthentication(request);

        using HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    [Fact]
    public async Task Admin_SettingsReads_AreForwardedOutsideDevelopment()
    {
        using RouterApplicationFactory factory = _fixture.CreateFactory(environment: Environments.Production);
        using HttpClient client = factory.CreateClient();
        using HttpRequestMessage request = new(HttpMethod.Get, "/api/v1/admin/llm");
        AddAuthentication(request);

        using HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task RoleAccess_WithoutAuthentication_ReturnsUnauthorized()
    {
        using RouterApplicationFactory factory = _fixture.CreateFactory(environment: Environments.Production);
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync("/api/v1/admin/role-access/users/summary");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task File_UnreachableEngine_MapsForwardingFailureMetric()
    {
        using RouterApplicationFactory factory = _fixture.CreateFactory("http://127.0.0.1:1");
        using HttpClient client = factory.CreateClient();
        using HttpRequestMessage request = new(
            HttpMethod.Get,
            "/api/v1/agent/files/file-1/download");
        AddAuthentication(request);

        using HttpResponseMessage response = await client.SendAsync(request);
        string metrics = await client.GetStringAsync("/metrics");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("openagent_router_forwarding_failures_total", metrics, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Chat_QueueFullDownstream_PassesThrough429WithRetryAfterAndProblemDetails()
    {
        using RouterApplicationFactory factory = _fixture.CreateFactory();
        using HttpClient client = factory.CreateClient();
        using HttpRequestMessage request = CreateChatRequest("queued out", "/api/v1/agent/chat/stream");

        using HttpResponseMessage response = await client.SendAsync(request);

        // 队列满是过载信号而不是转发故障：状态码、重试间隔和问题详情原样到达客户端，不被改写成流。
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal("1", Assert.Single(response.Headers.GetValues("Retry-After")));
        using JsonDocument problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("RuntimeQueueFull", problem.RootElement.GetProperty("title").GetString());
        Assert.Equal(8201, problem.RootElement.GetProperty("errorCode").GetInt32());
        Assert.Equal(1, problem.RootElement.GetProperty("retryAfterSeconds").GetInt32());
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
