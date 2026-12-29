using OpenAgent.Application.Tests.TestDoubles;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Contracts.Security;
using OpenAgent.Application.Conversation.Store;
using OpenAgent.Application.Execution;
using OpenAgent.Application.Exten;
using OpenAgent.Application.Runtime.Agent;
using OpenAgent.Engine.Host.Streaming;
using OpenAgent.Engine.Host;
using OpenAgent.Engine.Host.Endpoints.Chat;
using OpenAgent.Engine.Host.Endpoints.Conversations;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Hosting;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>
/// 本地进程内端到端验证：真实 Kestrel + 共享异常中间件 + RuntimeAgentExecutor +
/// AgentStreamWriter 的完整 SSE 链路（无 Postgres/Redis，存储与运行时为进程内替身，
/// 位于生产代码相同的 DI 位置）。覆盖两类用户可见缺陷：
/// 1) 工具调用事件缺名字/编号、结果退化为类型名字符串；
/// 2) 客户端停止生成被当作 Error 处理（日志与错误帧污染）。
/// </summary>
public sealed class SseToolStreamingTests
{
    internal const string DirectStreamProfileId = "test-profile";
    private const string TenantId = "tenant-1";
    private static readonly AgentUserContext User = new()
    {
        UserId = "user-1",
        TenantId = TenantId,
        IsAuthenticated = true
    };

    [Fact]
    public async Task Stream_ToolCall_EventsCarryNamePairingAndReadableResult()
    {
        // 工具真实执行（平台 get_current_user_profile）：tool_call 必须带稳定 id 与
        // 工具名，tool_result 必须配对同一 id、结果为可读文本而不是类型名字符串。
        var driver = new ToolInvokingDriver(
        [
            ("get_current_user_profile", new Dictionary<string, object?>())
        ],
        completion: "最终回答");
        await using StreamingHost host = await StreamingHost.StartAsync(driver);

        List<(string Event, JsonElement Data)> frames =
            await host.PostStreamAsync("tool-shape-conversation");

        Assert.Equal("conversation", frames[0].Event);

        (string _, JsonElement callData) = Assert.Single(frames, frame => frame.Event == "tool_call");
        Assert.Equal("get_current_user_profile", callData.GetProperty("toolName").GetString());
        string callId = callData.GetProperty("toolCallId").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(callId), "streamed tool call must carry a stable id");

        (string _, JsonElement resultData) = Assert.Single(frames, frame => frame.Event == "tool_result");
        Assert.Equal(callId, resultData.GetProperty("toolCallId").GetString());
        Assert.Equal("get_current_user_profile", resultData.GetProperty("toolName").GetString());
        string? resultContent = resultData.GetProperty("content").GetString();
        Assert.False(string.IsNullOrWhiteSpace(resultContent));
        Assert.DoesNotContain("AIContent", resultContent, StringComparison.Ordinal);

        (string _, JsonElement doneData) = Assert.Single(frames, frame => frame.Event == "done");
        Assert.True(doneData.GetProperty("done").GetBoolean());
        Assert.Equal("tool-shape-conversation", doneData.GetProperty("conversationId").GetString());
        // 正常结束的 done 不带 status，载荷与引入取消状态之前一致。
        Assert.False(doneData.TryGetProperty("status", out _));
    }

    [Fact]
    public async Task Stream_PersistsRequestedProfileOnAssistantMessage()
    {
        var driver = new ScriptedRuntimeDriver(
        [
            new AgentStreamEvent { Type = AgentStreamEventType.Content, Content = "reply" }
        ]);
        await using StreamingHost host = await StreamingHost.StartAsync(driver);
        const string conversationId = "profile-conversation";
        var frames = await host.PostStreamAsync(conversationId);
        Assert.DoesNotContain(frames, frame => frame.Event == "error");
        var record = await host.Store.GetRecordAsync(TenantId, conversationId);
        Assert.NotNull(record);
        var assistant = Assert.Single(record.Messages, message => message.Role == "assistant");
        Assert.Equal(DirectStreamProfileId, assistant.Metadata?.LlmProfileId);
    }

    [Fact]
    public async Task Stream_TitleUpdated_EmitsEventAndStoresTitleWithoutAdvancingVersion()
    {
        // 运行时（如 OpenCode）在后台生成会话标题后推送；此前平台丢弃该更新，
        // 标题永远停在首条用户消息的截取。
        var driver = new ScriptedRuntimeDriver(
        [
            new AgentStreamEvent { Type = AgentStreamEventType.TitleUpdated, Title = "  Credential refresh tokens  " },
            new AgentStreamEvent { Type = AgentStreamEventType.Content, Content = "回答" }
        ]);
        await using StreamingHost host = await StreamingHost.StartAsync(driver);

        List<(string Event, JsonElement Data)> frames =
            await host.PostStreamAsync("title-conversation", message: "请帮 credential.ts 加上刷新令牌支持");

        (string _, JsonElement titleData) = Assert.Single(frames, frame => frame.Event == "title_updated");
        Assert.Equal("Credential refresh tokens", titleData.GetProperty("title").GetString());
        ConversationRecord? record = await host.Store.GetRecordAsync(TenantId, "title-conversation");
        Assert.NotNull(record);
        Assert.Equal(ConversationStatus.Completed, record.Status);
        Assert.Equal("Credential refresh tokens", record.Title);
        // 创建 1 + 追加消息 1 + 状态 1：标题写入不推进版本，历史检查点保持有效。
        Assert.Equal(3, record.Version);
    }

    [Fact]
    public async Task Stream_ClientStopsGeneration_NoErrorFrameNoErrorLog_ConversationCancelled()
    {
        // 用户点击“停止生成”：客户端断开 SSE。旧实现会记一条 Error 级
        // “Unhandled exception mapped to ProblemDetails”，且可能写错误帧。
        var driver = new ScriptedRuntimeDriver(
        [
            new AgentStreamEvent { Type = AgentStreamEventType.Content, Content = "部分内容" }
        ],
        holdUntilCancelled: true);
        await using StreamingHost host = await StreamingHost.StartAsync(driver);
        List<string> received = [];
        bool sawContent = false;
        using var requestCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            using HttpRequestMessage request = new(
                HttpMethod.Post,
                $"{host.Endpoint}/api/v1/agent/chat/stream");
            request.Headers.Add("X-Conversation-Id", "cancel-conversation");
            using HttpResponseMessage response = await host.Client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                requestCancellation.Token);
            await using Stream stream = await response.Content.ReadAsStreamAsync(
                requestCancellation.Token);
            using var reader = new StreamReader(stream);
            while (!requestCancellation.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(requestCancellation.Token);
                if (line == null)
                {
                    break;
                }
                received.Add(line);
                if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    using JsonDocument frame = JsonDocument.Parse(line[5..].Trim());
                    if (frame.RootElement.ValueKind == JsonValueKind.Object &&
                        frame.RootElement.TryGetProperty("content", out JsonElement content) &&
                        content.ValueKind == JsonValueKind.String &&
                        content.GetString() == "部分内容")
                    {
                        sawContent = true;
                        break;
                    }
                }
            }

            requestCancellation.Cancel();
        }
        catch (OperationCanceledException)
        {
            // 读取端随取消抛出属预期。
        }

        Assert.True(sawContent, "Expected content frame before cancelling: " + string.Join("\n", received));

        using var propagation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        ConversationRecord? record = null;
        while (record is null or { Status: ConversationStatus.Running })
        {
            propagation.Token.ThrowIfCancellationRequested();
            record = await host.Store.GetRecordAsync(TenantId, "cancel-conversation");
            await Task.Delay(50);
        }

        Assert.Equal(ConversationStatus.Cancelled, record.Status);
        Assert.DoesNotContain(received, line =>
            line.Contains("event: error", StringComparison.Ordinal));
        Assert.DoesNotContain(host.Logs, entry =>
            entry.Level >= LogLevel.Error &&
            entry.Category.Contains("AgentExceptionHandler", StringComparison.Ordinal));
    }

    internal sealed record CapturedLog(LogLevel Level, EventId EventId, string Category, string Message, string? StackTrace);

    internal sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<CapturedLog> _logs = new();

        public IReadOnlyList<CapturedLog> Logs => _logs.ToList();

        public ILogger CreateLogger(string categoryName) =>
            new CapturingLogger(categoryName, _logs);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(
            string category,
            ConcurrentQueue<CapturedLog> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                sink.Enqueue(new CapturedLog(
                    logLevel,
                    eventId,
                    category,
                    formatter(state, exception),
                    logLevel >= LogLevel.Warning ? exception?.StackTrace : null));
        }
    }

    /// <summary>进程内 Engine 流式端点宿主：与生产装配相同的组件与中间件顺序。</summary>
    internal sealed class StreamingHost : IAsyncDisposable
    {
        private readonly WebApplication _application;
        private readonly CapturingLoggerProvider _loggerProvider;

        private StreamingHost(
            WebApplication application,
            InMemoryConversationStore store,
            CapturingLoggerProvider loggerProvider)
        {
            _application = application;
            Store = store;
            _loggerProvider = loggerProvider;
            Client = new HttpClient { BaseAddress = new Uri(Endpoint) };
        }

        internal InMemoryConversationStore Store { get; }

        internal HttpClient Client { get; }

        internal IServiceProvider Services => _application.Services;

        internal IReadOnlyList<CapturedLog> Logs => _loggerProvider.Logs;

        internal string Endpoint => _application.Services
            .GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single();

        public static async Task<StreamingHost> StartAsync(
            IAgentRuntimeDriver? driver = null,
            AgentConfig? agentConfig = null,
            Dictionary<string, string?>? settings = null,
            Action<IServiceCollection>? configure = null,
            LlmConfig? model = null,
            Action<WebApplication>? configureApplication = null,
            bool useConversationRuns = false)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = Environments.Production
            });
            builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");

            var capture = new CapturingLoggerProvider();
            // Match Program.cs so the real file-transfer fixture can exercise >30 MiB uploads.
            builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 256L * 1024 * 1024);
            builder.Services.AddSingleton<ILoggerProvider>(capture);
            builder.Services.AddSingleton(capture);

            IConfigurationRoot configuration = settings == null
                ? new ConfigurationBuilder().Build()
                : new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            builder.Services.AddSingleton<IConfiguration>(configuration);
            builder.Services.AddSingleton<ICurrentUserContext>(new FixedCurrentUserContext());
            var access = new Moq.Mock<IRoleAccessStore>();
            access.Setup(store => store.FindDeniedAgentsAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<SsoIdentity?>(),
                Moq.It.IsAny<string[]>(), Moq.It.IsAny<CancellationToken>()))
                .Returns(Task.FromResult<IReadOnlyList<string>>([]));
            builder.Services.AddSingleton(access.Object);
            builder.Services.AddAgentApplication(configuration);
            // 生产默认执行器（RuntimeAgentExecutor）；驱动由测试注入，未注入时
            // 由 configure 提供（如 OpenCodeSseTests 的 AddOpenCodeRuntime）。
            if (driver is not null)
            {
                builder.Services.RemoveAll<IAgentRuntimeDriver>();
                builder.Services.AddSingleton(driver);
            }
            // 与生产一致的替身注入位置：运行时解析与 LLM 客户端工厂替换为固定实现；
            // 聊天推理只走驱动，摘要客户端不可达属预期。
            builder.Services.RemoveAll<IAgentRuntimeResolver>();
            builder.Services.RemoveAll<AgentRuntimeResolver>();
            builder.Services.AddSingleton<IAgentRuntimeResolver>(
                new StaticRuntimeResolver(agentConfig ?? new AgentConfig(), model));
            builder.Services.RemoveAll<IConversationStore>();
            builder.Services.AddSingleton<IConversationStore, InMemoryConversationStore>();
            builder.Services.RemoveAll<IFileAssetRepository>();
            builder.Services.AddSingleton<IFileAssetRepository, EmptyFileAssetRepository>();
            // 与生产 Program 一致注册 Engine 的错误装配（ClientResultException 映射 +
            // 中文 SSE 文案）；此前用无参 AddAgentErrorHandling 导致流式错误帧走默认
            // ProblemDetails 投影，测试宿主与生产行为不一致。
            builder.Services.AddEngineErrorHandling();
            if (useConversationRuns)
            {
                builder.Services.AddSingleton<ConversationRunRegistry>();
                builder.Services.AddHostedService(services => services.GetRequiredService<ConversationRunRegistry>());
            }

            // 附加替换位于全部默认注册之后（RemoveAll 类替换才能生效）。
            configure?.Invoke(builder.Services);
            if (useConversationRuns)
            {
                // The in-memory store uses this identity in the producer's background scope.
                builder.Services.RemoveAll<ICurrentUserContext>();
                builder.Services.AddSingleton<ICurrentUserContext>(new FixedCurrentUserContext());
            }
            WebApplication application = builder.Build();
            // 本测试宿主环境下 WebHost.UseUrls 会被默认地址（localhost:5000）覆盖，
            // 并发跑多个宿主时必然端口冲突；Build 后显式写 Urls 才稳定生效。
            application.Urls.Clear();
            application.Urls.Add("http://127.0.0.1:0");
            application.UseAgentErrorHandling();
            configureApplication?.Invoke(application);
            if (useConversationRuns)
            {
                application.Use((context, next) =>
                {
                    context.Features.Set(new AgentRequestFeature(Guid.NewGuid().ToString("N"), User));
                    return next(context);
                });
                var routes = application.MapGroup("/api/v1/agent");
                routes.MapAgentChat();
                routes.MapConversations();
            }
            else
            {
                MapDirectStream(application);
            }
            await application.StartAsync().ConfigureAwait(false);
            var store = Assert.IsType<InMemoryConversationStore>(
                application.Services.GetRequiredService<IConversationStore>());
            return new StreamingHost(
                application,
                store,
                application.Services.GetRequiredService<CapturingLoggerProvider>());
        }

        private static void MapDirectStream(WebApplication application) =>
            application.MapPost("/api/v1/agent/chat/stream",
                async (HttpContext context, RuntimeAgentExecutor executor, CancellationToken ct) =>
            {
                ChatRequest? input = context.Request.HasJsonContentType()
                    ? await context.Request.ReadFromJsonAsync<ChatRequest>(ct).ConfigureAwait(false) : null;
                var request = new AgentRequest
                {
                    Query = input?.Message ?? "hello",
                    FileIds = input?.FileIds ?? [],
                    AgentId = "default",
                    LlmProfileId = DirectStreamProfileId,
                    ConversationId = context.Request.Headers["X-Conversation-Id"].FirstOrDefault()
                        ?? Guid.NewGuid().ToString("N"),
                    TraceId = Guid.NewGuid().ToString("N")
                };
                await AgentStreamWriter.WriteSseStreamAsync(
                    context,
                    executor.ExecuteStreamingAsync(request, User, ct),
                    request.TraceId,
                    request.ConversationId,
                    context.RequestServices.GetRequiredService<ILogger<StreamingHost>>(),
                    ct).ConfigureAwait(false);
            });

        internal async Task<List<(string Event, JsonElement Data)>> PostStreamAsync(
            string conversationId, IReadOnlyList<string>? fileIds = null, string? message = null, string? runtimeId = null)
        {
            using HttpRequestMessage request = new(
                HttpMethod.Post,
                "/api/v1/agent/chat/stream");
            request.Headers.Add("X-Conversation-Id", conversationId);
            if (fileIds is not null || message is not null || runtimeId is not null)
            {
                request.Content = JsonContent.Create(new ChatRequest
                {
                    Message = message ?? "hello", FileIds = fileIds?.ToList() ?? [],
                    Context = runtimeId is null ? null : new() { ["runtimeId"] = runtimeId }
                });
            }
            using HttpResponseMessage response = await Client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            Assert.True(response.IsSuccessStatusCode, $"stream failed: {response.StatusCode}");
            string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            return ParseSse(body);
        }

        internal static List<(string Event, JsonElement Data)> ParseSse(string body)
        {
            var frames = new List<(string Event, JsonElement Data)>();
            string? currentEvent = null;
            foreach (string rawLine in body.Split('\n'))
            {
                string line = rawLine.TrimEnd('\r');
                if (line.StartsWith("event: ", StringComparison.Ordinal))
                {
                    currentEvent = line["event: ".Length..];
                }
                else if (line.StartsWith("data: ", StringComparison.Ordinal)
                    && currentEvent != null)
                {
                    using JsonDocument document = JsonDocument.Parse(line["data: ".Length..]);
                    frames.Add((currentEvent, document.RootElement.Clone()));
                    currentEvent = null;
                }
            }
            return frames;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _application.DisposeAsync().ConfigureAwait(false);
        }

        private sealed class StaticRuntimeResolver(AgentConfig config, LlmConfig? model) : IAgentRuntimeResolver
        {
            public Task<AgentRuntimeProfile> ResolveAsync(
                string agentId,
                string llmProfileId,
                IAgentUserContext userContext,
                CancellationToken cancellationToken = default) =>
                Task.FromResult(new AgentRuntimeProfile
                {
                    AgentId = agentId,
                    Config = config,
                    Model = model ?? new LlmConfig { ModelId = "local-scripted-model" }
                });
        }

        private sealed class FixedCurrentUserContext : ICurrentUserContext
        {
            public string UserId => User.UserId;
            public string? TenantId => User.TenantId;
            public bool IsAuthenticated => true;
            public IReadOnlyList<string> Roles => [];
            public bool IsInRole(string role) => false;
        }

        private sealed class EmptyFileAssetRepository : IFileAssetRepository
        {
            public Task<IReadOnlyList<FileAsset>> ListRecentOutputsAsync(
                string conversationId, string tenantId, string userId, int limit, CancellationToken cancellationToken) =>
                Task.FromResult<IReadOnlyList<FileAsset>>([]);
            public Task CreateAsync(FileAsset asset, CancellationToken cancellationToken) =>
                Task.CompletedTask;

            public Task UpdateAsync(FileAsset asset, CancellationToken cancellationToken) =>
                Task.CompletedTask;

            public Task<FileAsset?> GetAsync(string fileId, CancellationToken cancellationToken) =>
                Task.FromResult<FileAsset?>(null);

            public Task<IReadOnlyList<FileAsset>> ListReferencedAsync(
                string conversationId,
                CancellationToken cancellationToken) =>
                Task.FromResult<IReadOnlyList<FileAsset>>([]);

            public Task EnsureConversationReferencesAsync(
                string conversationId,
                IReadOnlyList<string> fileIds,
                DateTimeOffset createdAt,
                CancellationToken cancellationToken) => Task.CompletedTask;

            public Task<bool> IsReferencedAsync(
                string conversationId,
                string fileId,
                CancellationToken cancellationToken) =>
                Task.FromResult(false);
        }
    }
}
