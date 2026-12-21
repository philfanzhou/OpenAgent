using OpenAgent.Application.Exten;
using OpenAgent.Runtime;
using Microsoft.EntityFrameworkCore;
using OpenAgent.Engine.Extensions;
using OpenAgent.Engine.Host;
using OpenAgent.Engine.Host.Endpoints.Admin.Roles;
using OpenAgent.Engine.Host.Endpoints.Admin;
using OpenAgent.Engine.Host.Endpoints.Admin.Runtime;
using OpenAgent.Engine.Host.Endpoints.Admin.Skills;
using OpenAgent.Engine.Host.Endpoints.Files;
using OpenAgent.Engine.Host.Files;
using OpenAgent.Engine.Host.Extensions;
using OpenAgent.Engine.Host.Health;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Host.Streaming;
using OpenAgent.Engine.Host.Security;
using OpenAgent.Engine.Hosting;
using OpenAgent.Framework;

var builder = WebApplication.CreateBuilder(args);

// 文件上传直连 Engine 时（或经 Router 转发到 Engine 时），Kestrel 默认 30 MB 请求体上限
// 会在进入端点校验前拒绝更大的附件；与 FileAssets:MaxFileSizeBytes（默认 100 MB，
// 单请求单文件）对齐放开，并留出 multipart 开销余量。
builder.WebHost.ConfigureKestrel(options =>
    options.Limits.MaxRequestBodySize = 256L * 1024 * 1024);

builder.Host.UseAgentSerilog("agent-engine");

builder.Services.AddAgentHost(builder.Configuration, options =>
{
    options.ServiceName = "openagent-engine";
    options.OpenTelemetrySource = "OpenAgent.Engine";
});

builder.Services.AddPlatformAdminPolicy();
builder.Services.AddAgentApplication(builder.Configuration);
builder.Services.AddOpenCodeRuntime(builder.Configuration);
builder.Services.AddOpenAgentFramework(builder.Configuration);
// 文件对象存储：本地磁盘缺省已由 AddFileAssetServices 注册；配置对象存储时替换为 S3。
builder.Services.AddFileAssetObjectStorage(builder.Configuration);

builder.Services.AddAgentEngine(builder.Configuration);
builder.Services.AddHealthChecks()
    .AddCheck<DatabaseHealthCheck>("database", tags: ["infrastructure", "ready"],
        timeout: TimeSpan.FromSeconds(5));
builder.Services.AddConfigurationProbeClient();
builder.Services.AddEngineErrorHandling();
builder.Services.AddSingleton<ConversationRunRegistry>();
builder.Services.AddHostedService(services => services.GetRequiredService<ConversationRunRegistry>());
builder.Services.AddSingleton<ChatTaskTracker>();
builder.Services.AddHostedService<ChatTaskStartupRecovery>();
var app = builder.Build();

// 显式开关在任意环境生效；部署 Compose 默认开启，全新数据库由此完成建表。
if (app.Configuration.GetValue<bool>("Database:ApplyMigrationsOnStartup"))
{
    await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
    IDbContextFactory<OpenAgentDbContext> contexts = scope.ServiceProvider.GetRequiredService<IDbContextFactory<OpenAgentDbContext>>();
    await using OpenAgentDbContext database = await contexts.CreateDbContextAsync();
    await database.Database.MigrateAsync();
}

app.UseAgentHost(builder.Configuration);
app.UseMiddleware<OpenAgent.Engine.Hosting.Security.AgentAccessMiddleware>();
// 工具桥复用主站端口：自闸门（loopback 远端 + 每轮 bearer）在用户上下文/准入之前短路桥流量，
// 不再为桥启动独立监听站点；主站无可 loopback 直连绑定时桥自动回退自建端点。
app.MapRuntimeToolBridge();
app.Use(async (context, next) =>
{
    if (context.Items.ContainsKey("oa.context"))
        context.Response.Headers["X-OpenAgent-Contract"] = "1";
    await next(context);
});
app.UseMiddleware<AgentUserContextMiddleware>();
app.UseMiddleware<EngineAdmissionMiddleware>();
var management = app.MapGroup("").RequireAuthorization(PlatformAdminPolicy.Name);
management.MapManagementEndpoints();
management.MapConfigurationEndpoints();
management.MapRuntimeEndpoints();
app.MapAgentEndpoints();
app.MapRoleAccessEndpoints();
app.MapFileShareDownloads();

app.Run();
