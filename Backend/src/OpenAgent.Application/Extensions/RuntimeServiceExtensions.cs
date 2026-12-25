using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Application.Conversation;
using OpenAgent.Application.Execution;
using OpenAgent.Application.Execution.Admission;
using OpenAgent.Application.Observability;
using OpenAgent.Capabilities.Files.Requests;

namespace OpenAgent.Application.Extensions;

internal static class RuntimeServiceExtensions
{
    // 只暴露只读快照，准入器的生命周期仍由原有单例注册管理。
    private sealed class AdmissionLoadSource(TurnAdmission admission) : ITurnAdmissionLoadSource
    {
        public TurnAdmissionLoad GetLoad() => admission.GetLoad();
    }

    internal static IServiceCollection AddRuntimeServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<AdmissionOptions>().Bind(configuration.GetSection(AdmissionOptions.SectionName))
            .Validate(limits => limits.MaxConcurrentTurns is > 0 and <= 128
                && limits.MaxQueuedTurns is >= 0 and <= 4096
                && limits.MaxConcurrentPerTenant > 0 && limits.MaxConcurrentPerTenant <= limits.MaxConcurrentTurns
                && limits.MaxQueuedPerTenant >= 0 && limits.MaxQueuedPerTenant <= limits.MaxQueuedTurns
                && limits.MaxConcurrentPerUser > 0 && limits.MaxQueuedPerUser >= 0
                && limits.QueueTimeoutSeconds is > 0 and <= 3600
                && limits.ExecutionTimeoutSeconds is > 0 and <= 86400
                && limits.RetryAfterSeconds is > 0 and <= 3600
                && limits.MemoryPressureHeadroomPercent is >= 1 and <= 50
                && limits.MemoryPressureSamplingSeconds is >= 1 and <= 60, "Invalid runtime admission limits.")
            .ValidateOnStart();
        // 内存压力准入（#349）：高压时新轮次排队而非执行；采样失败按无压力处理。
        services.TryAddSingleton<IMemoryLoadSource, SystemMemoryLoadSource>();
        services.TryAddSingleton<TurnAdmission>();
        services.TryAddSingleton<ITurnAdmissionLoadSource, AdmissionLoadSource>();
        services.TryAddScoped<AgentRuntimeResolver>();
        services.TryAddScoped<IModelCatalog, ModelCatalog>();
        services.TryAddScoped<IAgentRuntimeResolver>(provider => provider.GetRequiredService<AgentRuntimeResolver>());
        services.TryAddSingleton(provider => new TurnAuditWarning(
            provider.GetService<ILogger<RuntimeAgentExecutor>>() ?? NullLogger<RuntimeAgentExecutor>.Instance,
            provider.GetService<TraceExportStatus>()?.IsConfigured == true));
        // 宿主注入 IAgentRuntimeDriver；未注册时明确失败，不静默回退到进程内推理。
        services.TryAddScoped(provider => new RuntimeAgentExecutor(
            provider.GetRequiredService<IAgentRuntimeResolver>(),
            provider.GetServices<IAgentRuntimeDriver>(),
            provider.GetRequiredService<ConversationAgentResolver>(),
            provider.GetRequiredService<FileAssetRequestResolver>(),
            provider.GetRequiredService<RuntimePreparation>(),
            provider.GetRequiredService<TurnAuditWarning>(),
            provider.GetRequiredService<TurnAdmission>(),
            provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<AdmissionOptions>>(),
            provider.GetService<IRuntimeProfileRepository>(),
            provider.GetService<IConfiguredRuntimeProfiles>(),
            provider.GetService<OpenAgent.Contracts.Files.IFileAssetService>()));        services.TryAddScoped<RuntimePreparation>();
        return services;
    }
}
