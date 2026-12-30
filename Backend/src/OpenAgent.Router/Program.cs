using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Hosting;
using OpenAgent.Router;
using OpenAgent.Router.Security;
using OpenAgent.Router.Middleware;

var builder = WebApplication.CreateBuilder(args);

// 上传请求先过 Router 再转发 Engine；Kestrel 默认 30 MB 请求体上限会在转发前拒绝
// 更大的附件，这里与 Engine 侧的 FileAssets 上限（默认 100 MB，单请求单文件）对齐
// 放开，并留出 multipart 开销余量。
builder.WebHost.ConfigureKestrel(options =>
    options.Limits.MaxRequestBodySize = 256L * 1024 * 1024);

builder.Host.UseAgentSerilog("agent-router");

builder.Services.AddAgentHost(builder.Configuration, options =>
{
    options.ServiceName = "openagent-router";
    options.OpenTelemetrySource = "OpenAgent.Router";
    options.AdditionalTraceSources = ["YARP.ReverseProxy"];
});

builder.Services.AddHttpClient(EngineApiKeyIdentityResolver.ClientName);
builder.Services.AddHttpClient("PlatformRoles", client => client.Timeout = TimeSpan.FromSeconds(5)).ConfigurePrimaryHttpMessageHandler(
    () => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddScoped<EngineRoleReader>();
builder.Services.AddScoped<IChannelUserResolver, EngineChannelUserResolver>();
builder.Services.AddScoped<IThirdPartyApiKeyIdentityResolver, EngineApiKeyIdentityResolver>();
builder.Services.AddAuthorization();

builder.Services.AddScoped<IAgentUserContext>(sp =>
    sp.GetRequiredService<IHttpContextAccessor>().HttpContext?.Features.Get<IAgentUserContext>()
    ?? throw new InvalidOperationException("Router user middleware has not run."));

builder.Services.AddRouterRuntime(builder.Configuration);
builder.Services.AddSingleton<IAgentAccessControl, AgentVisibilityService>();
builder.Services.AddAgentErrorHandling();

builder.Services.AddHttpForwarder();

builder.Services.AddHealthChecks()
    .AddCheck<RouterHealthCheck>("router", tags: new[] { "live" })
    .AddCheck<RouterReadyCheck>("router-ready", tags: ["ready"],
        timeout: TimeSpan.FromSeconds(5));

var app = builder.Build();

app.UseAgentHost(builder.Configuration);
app.UseMiddleware<OpenAgent.Engine.Hosting.Security.AgentAccessMiddleware>();
app.UseMiddleware<JwtUserContextMiddleware>();
app.UseWhen(RateLimitingMiddleware.AppliesTo,
    branch => branch.UseMiddleware<RateLimitingMiddleware>());
app.UseWhen(
    context => !context.Items.ContainsKey(AgentClaimTypes.Context)
        && context.Request.Path.StartsWithSegments("/api/v1/agent/chat"),
    branch =>
    {
        branch.UseMiddleware<IdempotencyMiddleware>();
        branch.UseMiddleware<QueryCacheMiddleware>();
    });
app.MapRouterEndpoints();

app.Run();
