using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using OpenAgent.Application.Conversation.Store;
using OpenAgent.Application.Exten;
using OpenAgent.Capabilities.Tests.TestDoubles;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Config;
using OpenAgent.Engine.Hosting;
using OpenAgent.Engine.Tests.TestDoubles;
using OpenAgent.Engine.Host;
using OpenAgent.Engine.Host.Extensions;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Host.Streaming;
using OpenAgent.Engine.Runtime;
using OpenAgent.Runtime;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>
/// 场景宿主：按 Program.cs 的装配与中间件顺序启动真实 Kestrel —— 真实认证（Bearer API Key）、
/// 用户上下文、错误处理、主站端口的工具桥、OpenCode/Pi 运行时与 Agent 端点。
/// PostgreSQL/Redis/S3 等外部依赖换成进程内存储；配置读取、授权、能力发现与执行链路均为生产实现。
/// </summary>
internal sealed class ScenarioHost : IAsyncDisposable
{
    private readonly WebApplication _application;
    private readonly SseToolStreamingTests.CapturingLoggerProvider _logs;
    private bool _ownsRoot = true;

    private ScenarioHost(
        WebApplication application,
        ScenarioWorld world,
        ScenarioIdentities identities,
        ScenarioConversationStore store,
        SseToolStreamingTests.CapturingLoggerProvider logs,
        string root)
    {
        _application = application;
        _logs = logs;
        World = world;
        Identities = identities;
        Store = store;
        Root = root;
        Client = new HttpClient { BaseAddress = new Uri(Endpoint) };
    }

    /// <summary>
    /// 模拟引擎重启：停掉当前进程宿主（运行时进程随之回收），用同一份会话存储、配置与
    /// 会话状态目录启动一个新宿主，对应“持久化数据还在、进程内存全部丢失”的恢复场景。
    /// </summary>
    internal async Task<ScenarioHost> RestartAsync(ScenarioOptions? options = null)
    {
        ScenarioHost next = await StartAsync(options, this);
        _ownsRoot = false;
        Client.Dispose();
        if (_unhandledHook is not null)
        {
            AppDomain.CurrentDomain.FirstChanceException -= _unhandledHook;
        }
        await _application.StopAsync();
        await _application.DisposeAsync();
        return next;
    }

    internal ScenarioWorld World { get; }

    internal ScenarioIdentities Identities { get; }

    internal ScenarioConversationStore Store { get; }

    internal IServiceProvider Services => _application.Services;

    internal HttpClient Client { get; }

    /// <summary>本次宿主的临时根目录（工作区、会话状态、对象存储）。</summary>
    internal string Root { get; }

    internal string Endpoint => _application.Urls.Single();

    internal IReadOnlyList<SseToolStreamingTests.CapturedLog> Logs => _logs.Logs;

    /// <summary>启动后出现的首批未处理异常（含抛出点堆栈），只用于把失败原因带进断言消息。</summary>
    internal System.Collections.Concurrent.ConcurrentQueue<string> Unhandled { get; } = new();

    private EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs>? _unhandledHook;

    private void CaptureUnhandled()
    {
        _unhandledHook = (_, args) =>
        {
            if (args.Exception is AgentException or InvalidOperationException or KeyNotFoundException or ArgumentException
                && Unhandled.Count < 4)
            {
                Unhandled.Enqueue(args.Exception.GetType().Name + ": " + args.Exception.Message + "\n" + args.Exception.StackTrace);
            }
        };
        AppDomain.CurrentDomain.FirstChanceException += _unhandledHook;
    }

    /// <summary>把 SSE 正文、告警日志与未处理异常拼成一段诊断文本。</summary>
    internal string Diagnostics(SseResult result) =>
        result.Body + Environment.NewLine + string.Join(Environment.NewLine, Logs
            .Where(entry => entry.Level >= LogLevel.Warning).Select(entry => $"{entry.Level} {entry.Category}: {entry.Message}"))
            + Environment.NewLine + string.Join(Environment.NewLine, Unhandled);

    /// <summary>
    /// 等待测试进程直接子进程中的 OpenCode 数量达到 expected（进程回收/保活的可观测口径），
    /// 超时返回当时的数量。仅在 Unix（ps）可用；其他平台返回 -1。
    /// </summary>
    internal async Task<int> WaitForOpenCodeProcessesAsync(int expected, TimeSpan timeout)
    {
        if (OperatingSystem.IsWindows())
        {
            return -1;
        }
        Stopwatch stopwatch = Stopwatch.StartNew();
        int count;
        do
        {
            count = CountOpenCodeChildren();
            if (count == expected)
            {
                return count;
            }
            await Task.Delay(100);
        } while (stopwatch.Elapsed < timeout);
        return count;
    }

    private static int CountOpenCodeChildren()
    {
        using Process ps = Process.Start(new ProcessStartInfo("ps", "-axo ppid=,comm=")
        {
            RedirectStandardOutput = true, UseShellExecute = false
        })!;
        int parent = Environment.ProcessId;
        return ps.StandardOutput.ReadToEnd().Split('\n')
            .Select(line => line.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
            .Where(parts => parts.Length >= 2 && parts[0] == parent.ToString() && parts[^1].Contains("opencode", StringComparison.Ordinal))
            .Count();
    }

    internal static async Task<ScenarioHost> StartAsync(ScenarioOptions? options = null, ScenarioHost? prior = null)
    {
        options ??= new ScenarioOptions();
        ScenarioFactAttribute.RequirePrerequisite("OPENAGENT_TEST_OPENCODE");
        if (options.EnablePi)
        {
            ScenarioFactAttribute.RequirePrerequisite("OPENAGENT_TEST_PI_ACP");
        }
        string root = prior?.Root ?? Path.Combine(Path.GetTempPath(), "openagent-scenario-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        ScenarioWorld world = prior?.World ?? new ScenarioWorld()
        {
            Agents = new InMemoryAgentConfigRepository(),
            Models = new InMemoryLlmConfigRepository(),
            Mcp = new InMemoryMcpConfigRepository(),
            Skills = new ScenarioSkillStore(),
            FileAssets = new RecordingFileAssetRepository(),
            Secrets = new ScenarioSecrets(),
            Roles = new ScenarioRoleStore(),
            Objects = new ScenarioObjectStore(Path.Combine(root, "objects")),
            Rag = new OpenAgent.Capabilities.Rag.RagRegistry()
        };
        Dictionary<string, string?> settings = new(StringComparer.OrdinalIgnoreCase)
        {
            // 生产默认为 AllowAll；场景显式切换到按 Claims 授权。
            ["Authorization:Mode"] = options.AuthorizationMode,
            ["Authentication:Mode"] = "Basic",
            ["Authentication:EnableApiKey"] = "true",
            ["OpenCode:Executable"] = Environment.GetEnvironmentVariable("OPENAGENT_TEST_OPENCODE"),
            ["OpenCode:WorkspaceRoot"] = Path.Combine(root, "workspaces"),
            ["OpenCode:SessionStateRoot"] = Path.Combine(root, "sessions"),
            ["OpenCode:TurnTimeoutSeconds"] = options.TurnTimeoutSeconds.ToString(),
            ["OpenCode:RequestTimeoutSeconds"] = "30",
            ["OpenCode:KeepAliveSeconds"] = options.NoKeepAlive ? "0" : "300",
            ["FileAssets:Enabled"] = options.EnableFiles ? "true" : "false",
            ["LocalDevelopment:FileStorageRoot"] = Path.Combine(root, "objects")
        };
        for (int index = 0; index < options.NativeTools.Count; index++)
        {
            settings[$"OpenCode:AllowedNativeTools:{index}"] = options.NativeTools[index];
        }
        if (options.EnablePi)
        {
            settings["Pi:Enabled"] = "true";
            settings["Pi:Executable"] = Environment.GetEnvironmentVariable("OPENAGENT_TEST_PI_ACP");
            settings["Pi:AllowedTenants:0"] = ScenarioWorld.TenantA;
        }
        foreach ((string key, string? value) in options.Settings)
        {
            settings[key] = value;
        }

        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production
        });
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.WebHost.ConfigureKestrel(context => context.Limits.MaxRequestBodySize = 256L * 1024 * 1024);
        builder.Logging.ClearProviders();
        SseToolStreamingTests.CapturingLoggerProvider logs = new();
        builder.Services.AddSingleton<ILoggerProvider>(logs);
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        builder.Services.AddSingleton(configuration);
        builder.Services.AddAgentHost(configuration, host =>
        {
            host.EnableJwtAuth = true;
            host.EnableSwagger = false;
            host.EnableHealthChecks = false;
            host.EnableOpenTelemetry = false;
            host.EnableCors = false;
        });
        // 身份与密钥解析器在认证/配置之前登记：ApiKeyAuthenticationHandler 与 MCP 凭据解析均从容器取得。
        ScenarioIdentities identities = prior?.Identities ?? new ScenarioIdentities();
        builder.Services.AddSingleton<IThirdPartyApiKeyIdentityResolver>(identities);
        builder.Services.RemoveAll<IAgentSecretResolver>();
        builder.Services.AddSingleton<IAgentSecretResolver>(world.Secrets);
        builder.Services.AddAgentApplication(configuration);
        builder.Services.AddOpenCodeRuntime(configuration);

        // 与 AddAgentEngine 相同的真实配置服务，仅仓储与缓存后端换成进程内实现。
        ConfigurationService configs = new(world.Agents, world.Models, new FakeRedisConnectionProvider(),
            Options.Create(new AgentConfigSourceOptions()), world.Secrets, NullLogger<ConfigurationService>.Instance);
        builder.Services.AddSingleton(configs);
        builder.Services.AddSingleton<IAgentConfigProvider>(configs);
        builder.Services.AddSingleton<ILlmConfigProvider>(configs);
        builder.Services.AddSingleton<IAgentConfigRepository>(world.Agents);
        builder.Services.AddSingleton<ILlmConfigRepository>(world.Models);
        builder.Services.AddSingleton(world.Mcp);
        builder.Services.AddSingleton<IMcpConfigRepository>(world.Mcp);
        builder.Services.AddSingleton<IRoleAccessStore>(world.Roles);
        builder.Services.RemoveAll<IRagRegistry>();
        builder.Services.AddSingleton<IRagRegistry>(world.Rag);
        builder.Services.RemoveAll<ISkillCatalog>();
        builder.Services.AddSingleton<ISkillCatalog>(new SkillCatalogStore(world.Skills));
        builder.Services.RemoveAll<IFileObjectStore>();
        builder.Services.AddSingleton<IFileObjectStore>(world.Objects);
        builder.Services.AddSingleton<IFileAssetRepository>(world.FileAssets);
        builder.Services.AddSingleton<IFileShareRepository>(new RecordingFileShareRepository());
        builder.Services.RemoveAll<IConversationStore>();
        // 当前用户上下文沿用生产注册（Scoped HttpCurrentUserContext）；会话存储换成进程内实现。
        ScenarioConversationStore store = prior?.Store ?? new ScenarioConversationStore();
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton<IConversationStore>(store);
        builder.Services.AddSingleton<IConversationStore>(store);
        builder.Services.AddSingleton<ConversationRunRegistry>();
        builder.Services.AddHostedService(services => services.GetRequiredService<ConversationRunRegistry>());
        builder.Services.AddSingleton<ShutdownService>();
        builder.Services.AddEngineErrorHandling();

        WebApplication application = builder.Build();
        application.Urls.Clear();
        application.Urls.Add("http://127.0.0.1:0");
        // 中间件顺序与 Program.cs 一致。
        application.UseAgentHost(configuration);
        application.UseAgentErrorHandling();
        application.MapRuntimeToolBridge();
        application.UseMiddleware<AgentUserContextMiddleware>();
        application.UseMiddleware<EngineAdmissionMiddleware>();
        application.MapAgentEndpoints();
        if (prior is null)
        {
            world.SeedAgent(ScenarioWorld.TenantA, "default", _ => { });
            world.SeedAgent(ScenarioWorld.TenantB, "default", _ => { });
        }
        await application.StartAsync();
        ScenarioHost host = new(application, world, identities, store, logs, root);
        host.CaptureUnhandled();
        return host;
    }

    /// <summary>构造带调用方凭据的请求；who 为 null 表示匿名请求。</summary>
    internal HttpRequestMessage CreateRequest(ScenarioIdentity? who, HttpMethod method, string path)
    {
        HttpRequestMessage request = new(method, path);
        if (who is not null)
        {
            request.Headers.Authorization = new("Bearer", who.ApiKey);
        }
        return request;
    }

    internal async Task<HttpResponseMessage> SendAsync(
        ScenarioIdentity? who, HttpMethod method, string path, object? body = null)
    {
        using HttpRequestMessage request = CreateRequest(who, method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }
        return await Client.SendAsync(request);
    }

    internal async Task<JsonElement> GetJsonAsync(ScenarioIdentity who, string path)
    {
        using HttpResponseMessage response = await SendAsync(who, HttpMethod.Get, path);
        Assert.True(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
    }

    /// <summary>构造一轮流式对话请求（凭据、会话头与请求体）。</summary>
    internal HttpRequestMessage ChatRequest(
        ScenarioIdentity who,
        string conversationId,
        string message,
        string? llmProfileId = null,
        string? runtimeId = null,
        string? agentId = null,
        IReadOnlyList<string>? fileIds = null)
    {
        Dictionary<string, object> context = new();
        if (llmProfileId is not null) context[ChatRequestContext.LlmProfileIdKey] = llmProfileId;
        if (runtimeId is not null) context[ChatRequestContext.RuntimeIdKey] = runtimeId;
        if (agentId is not null) context[ChatRequestContext.AgentIdKey] = agentId;
        HttpRequestMessage request = CreateRequest(who, HttpMethod.Post, "/api/v1/agent/chat/stream");
        request.Headers.Add("X-Conversation-Id", conversationId);
        request.Content = JsonContent.Create(new ChatRequest
        {
            Message = message, FileIds = fileIds?.ToList() ?? [], Context = context.Count == 0 ? null : context
        });
        return request;
    }

    /// <summary>发送一轮流式对话并读完整条 SSE 流。</summary>
    internal async Task<SseResult> StreamAsync(
        ScenarioIdentity who,
        string conversationId,
        string message,
        string? llmProfileId = null,
        string? runtimeId = null,
        string? agentId = null,
        IReadOnlyList<string>? fileIds = null)
    {
        using HttpRequestMessage request = ChatRequest(who, conversationId, message, llmProfileId, runtimeId, agentId, fileIds);
        using HttpResponseMessage response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        string body = await response.Content.ReadAsStringAsync();
        return new SseResult(response.StatusCode, body, SseToolStreamingTests.StreamingHost.ParseSse(body));
    }

    /// <summary>直接读取已持久化的会话记录（不限用户），供跨租户断言使用。</summary>
    internal OpenAgent.Contracts.Conversation.ConversationRecord? RecordAsync(string tenantId, string conversationId) =>
        Store.Peek(tenantId, conversationId);

    /// <summary>上传一个文件（multipart，单文件），返回响应 JSON。</summary>
    internal async Task<JsonElement> UploadAsync(ScenarioIdentity who, string fileName, string contentType, byte[] content)
    {
        using MultipartFormDataContent form = new();
        ByteArrayContent file = new(content);
        file.Headers.ContentType = new(contentType);
        form.Add(file, "file", fileName);
        using HttpRequestMessage request = CreateRequest(who, HttpMethod.Post, "/api/v1/agent/files");
        request.Content = form;
        using HttpResponseMessage response = await Client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, $"upload: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        if (_unhandledHook is not null)
        {
            AppDomain.CurrentDomain.FirstChanceException -= _unhandledHook;
        }
        await _application.DisposeAsync();
        if (!_ownsRoot)
        {
            return;
        }
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
        catch (IOException)
        {
            // 运行时进程退出后偶发的延迟释放不影响断言；临时目录由系统清理。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
