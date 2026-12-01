using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Infrastructure;
using OpenAgent.Contracts.Security;
using OpenAgent.Contracts.Skills;
using OpenAgent.Framework.Configuration;
using OpenAgent.Framework.Conversations;
using OpenAgent.Framework.Skills;
using OpenAgent.Framework.Security;
using StackExchange.Redis;

namespace OpenAgent.Framework;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddOpenAgentFramework(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        StorageOptions storage = configuration.GetSection(StorageOptions.SectionName).Get<StorageOptions>() ?? new();
        if (!string.Equals(storage.Provider, "PostgreSql", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(storage.Provider, "Postgres", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException(
                $"Storage provider '{storage.Provider}' is not registered. Add its Infrastructure adapter first.");
        }

        string connectionString = configuration.GetConnectionString(storage.ConnectionStringName)
            ?? throw new InvalidOperationException($"ConnectionStrings:{storage.ConnectionStringName} is required.");
        services.AddDbContextFactory<OpenAgentDbContext>(options => options.UseNpgsql(connectionString, postgres => postgres.MigrationsHistoryTable("__EFMigrationsHistory", "public")));
        services.Configure<StorageOptions>(options =>
            configuration.GetSection(StorageOptions.SectionName).Bind(options));
        services.Configure<ConversationCacheOptions>(options =>
            configuration.GetSection(ConversationCacheOptions.SectionName).Bind(options));

        // The durable conversation store evaluates tenant/user ownership from
        // the request-scoped current-user context, so it must not be captured
        // by a singleton registration.
        services.AddScoped<EfCoreConversationStore>();
        services.AddScoped<IThirdPartyApiKeyIdentityResolver, EfThirdPartyApiKeyIdentityResolver>();
        // 交互日志只有持久化实现：与 conversation_messages 一样落 PostgreSQL，无进程内降级。
        services.AddSingleton<ILlmInteractionStore, EfCoreLlmInteractionStore>();
        services.AddSingleton<IFileAssetRepository, EfCoreFileAssetRepository>();
        services.AddSingleton<IFileShareRepository, EfCoreFileShareRepository>();
        services.AddSingleton<ISkillDefinitionRepository, EfCoreSkillDefinitionRepository>();
        services.AddSingleton<IAgentConfigRepository, AgentConfigRepository>();
        services.AddSingleton<ILlmConfigRepository, LlmConfigRepository>();
        services.AddSingleton<IRuntimeProfileRepository, RuntimeProfileRepository>();
        services.AddSingleton<ConfigurationInvalidation>(provider => new(
            provider.GetService<IConnectionMultiplexer>(), provider.GetRequiredService<ILogger<ConfigurationInvalidation>>()));
        services.AddHostedService(provider => provider.GetRequiredService<ConfigurationInvalidation>());
        services.AddSingleton<IMcpConfigRepository, McpConfigRepository>();
        services.AddSingleton<IResourcePolicyStore, ResourcePolicyStore>();

        ConversationCacheOptions cache = configuration.GetSection(ConversationCacheOptions.SectionName)
            .Get<ConversationCacheOptions>() ?? new();
        string? redisConnectionString = !string.IsNullOrWhiteSpace(cache.ConnectionString)
            ? cache.ConnectionString
            : configuration.GetConnectionString("Redis");
        if (cache.Enabled && !string.IsNullOrWhiteSpace(redisConnectionString))
        {
            services.TryAddSingleton<IConnectionMultiplexer>(serviceProvider =>
            {
                ConfigurationOptions options = ConfigurationOptions.Parse(redisConnectionString);
                options.AbortOnConnectFail = false;
                options.ConnectRetry = 3;
                options.ConnectTimeout = 5_000;
                return ConnectionMultiplexer.Connect(options);
            });
            services.AddSingleton<IConversationCache, RedisConversationCache>();
            services.AddScoped<IConversationStore>(serviceProvider => new WriteThroughConversationStore(
                serviceProvider.GetRequiredService<EfCoreConversationStore>(),
                serviceProvider.GetRequiredService<IConversationCache>(),
                serviceProvider.GetRequiredService<ICurrentUserContext>(),
                serviceProvider.GetRequiredService<ILogger<WriteThroughConversationStore>>()));
            services.Replace(ServiceDescriptor.Singleton<IConversationLock, RedisConversationLock>());
        }
        else
        {
            services.AddScoped<IConversationStore>(serviceProvider =>
                serviceProvider.GetRequiredService<EfCoreConversationStore>());
        }

        return services;
    }
}
