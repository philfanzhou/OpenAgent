using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Contracts.Skills;
using OpenAgent.Engine.Abstractions;
using OpenAgent.Engine.Config;
using OpenAgent.Engine.Management.Skills;
using OpenAgent.Engine.Models;
using OpenAgent.Engine.Redis;
using OpenAgent.Engine.Registry;
using OpenAgent.Engine.Runtime;
using StackExchange.Redis;

namespace OpenAgent.Engine.Extensions;

internal static class ServiceCollectionExtensions
{
    private const int HealthCheckTimeoutSeconds = 5;

    public static IServiceCollection AddAgentEngine(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<HeartbeatOptions>(configuration.GetSection("Heartbeat"));
        services.Configure<AgentConfigSourceOptions>(
            configuration.GetSection(AgentConfigSourceOptions.SectionName));

        // Factory uses GetService so island mode works even when IConnectionMultiplexer
        // is not registered (e.g. Core's Redis connection string is empty).
        services.AddSingleton<IRedisConnectionProvider>(sp =>
            new RedisConnectionProvider(sp.GetService<IConnectionMultiplexer>()));

        services.AddDataProtection();
        // Tenant secrets must decrypt across every engine instance sharing one
        // database, so persist the key ring to the shared Redis when available.
        services.AddSingleton<IConfigureOptions<KeyManagementOptions>>(serviceProvider =>
            new ConfigureOptions<KeyManagementOptions>(options =>
            {
                if (serviceProvider.GetService<IConnectionMultiplexer>() is null)
                {
                    return;
                }
                options.XmlRepository = new SharedRedisXmlRepository(
                    serviceProvider.GetRequiredService<IRedisConnectionProvider>());
            }));
        services.Replace(ServiceDescriptor.Singleton<IAgentSecretResolver>(serviceProvider =>
            new ConfigurationSecretResolver(
                configuration,
                serviceProvider.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>())));
        services.AddSingleton(serviceProvider => new ConfigurationService(
            serviceProvider.GetRequiredService<IAgentConfigRepository>(),
            serviceProvider.GetRequiredService<ILlmConfigRepository>(),
            serviceProvider.GetRequiredService<IRedisConnectionProvider>(),
            serviceProvider.GetRequiredService<IOptions<AgentConfigSourceOptions>>(),
            serviceProvider.GetRequiredService<IAgentSecretResolver>(),
            serviceProvider.GetRequiredService<ILogger<ConfigurationService>>()));
        services.AddSingleton<ILlmConfigProvider>(serviceProvider =>
            serviceProvider.GetRequiredService<ConfigurationService>());
        services.AddSingleton<McpProfileManagementService>();
        services.AddSingleton<SkillCatalogStore>();
        services.AddSingleton<ISkillCatalogStore>(serviceProvider =>
            serviceProvider.GetRequiredService<SkillCatalogStore>());
        services.Replace(ServiceDescriptor.Singleton<ISkillCatalog>(serviceProvider =>
            serviceProvider.GetRequiredService<SkillCatalogStore>()));

        services.AddSingleton<ISkillPackageManagementService, SkillPackageManagementService>();

        services.AddSingleton<IAgentConfigProvider>(serviceProvider =>
            serviceProvider.GetRequiredService<ConfigurationService>());

        services.AddHostedService<RedisRagRegistrar>();

        services.AddHealthChecks()
            .AddCheck("engine", () => HealthCheckResult.Healthy("Engine is alive"), tags: ["live"])
            .AddCheck<RedisHealthCheck>("redis", tags: ["infrastructure", "ready"],
                timeout: TimeSpan.FromSeconds(HealthCheckTimeoutSeconds))
            .AddCheck<ConfigHealthCheck>("agent-config", tags: ["ready"],
                timeout: TimeSpan.FromSeconds(HealthCheckTimeoutSeconds))
            .AddCheck<LlmHealthCheck>("model-config", tags: ["ready"],
                timeout: TimeSpan.FromSeconds(HealthCheckTimeoutSeconds));

        services.AddSingleton<IEngineRegistry, RedisRegistry>();
        services.AddHostedService<HeartbeatService>();
        // 仪表要随宿主启动就存在，不能等第一次被解析：直接作为宿主服务注册。
        services.AddHostedService<RuntimeLoadMetrics>();

        services.AddSingleton<ShutdownService>();
        services.AddHostedService(sp => sp.GetRequiredService<ShutdownService>());

        return services;
    }
}
