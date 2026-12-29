using OpenAgent.Application.Exten;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Host.Streaming;
using OpenAgent.Engine.Hosting;
using OpenAgent.Engine.Hosting.Security;
using OpenAgent.Runtime;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Engine.Host.Extensions;

internal static class EnginePipelineExtensions
{
    internal static void AddEngineExecution(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddAgentApplication(configuration);
        services.AddOpenCodeRuntime(configuration);
    }

    internal static void AddEngineStreaming(this IServiceCollection services)
    {
        services.AddEngineErrorHandling();
        services.AddSingleton<ConversationRunRegistry>();
        services.AddHostedService(provider => provider.GetRequiredService<ConversationRunRegistry>());
    }

    internal static void UseEnginePipeline(this WebApplication app, IConfiguration configuration)
    {
        app.UseAgentHost(configuration);
        app.UseMiddleware<AgentAccessMiddleware>();
        // 工具桥复用主站端口：自闸门（loopback 远端 + 每轮 bearer）在用户上下文/准入之前短路桥流量，
        // 不再为桥启动独立监听站点；主站无可 loopback 直连绑定时桥自动回退自建端点。
        app.MapRuntimeToolBridge();
        app.Use(async (context, next) =>
        {
            if (context.Items.ContainsKey(AgentClaimTypes.Context))
                context.Response.Headers["X-OpenAgent-Contract"] = "1";
            await next(context);
        });
        app.UseMiddleware<AgentUserContextMiddleware>();
        app.UseMiddleware<EngineAdmissionMiddleware>();
        app.MapAgentEndpoints();
    }
}
