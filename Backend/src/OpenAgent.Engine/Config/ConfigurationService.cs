using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Abstractions;
using OpenAgent.Engine.Observability;
using StackExchange.Redis;

namespace OpenAgent.Engine.Config;

/// <summary>
/// Manages tenant-owned Agent and LLM configurations and their disposable Redis caches.
/// </summary>
public sealed class ConfigurationService : IAgentConfigProvider, ILlmConfigProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IAgentConfigRepository _agents;
    private readonly ILlmConfigRepository _models;
    private readonly IRedisConnectionProvider _redis;
    private readonly IAgentSecretResolver _secrets;
    private readonly ILogger<ConfigurationService> _logger;
    private readonly TimeSpan _cacheTtl;

    internal ConfigurationService(
        IAgentConfigRepository agents,
        ILlmConfigRepository models,
        IRedisConnectionProvider redis,
        IOptions<AgentConfigSourceOptions> options,
        IAgentSecretResolver secrets,
        ILogger<ConfigurationService> logger)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.Value.RedisCacheTtlSeconds);
        _agents = agents;
        _models = models;
        _redis = redis;
        _secrets = secrets;
        _logger = logger;
        _cacheTtl = TimeSpan.FromSeconds(options.Value.RedisCacheTtlSeconds);
    }

    public async Task<AgentConfig?> GetConfigAsync(
        string agentId, string tenantId, CancellationToken cancellationToken = default)
    {
        AgentConfigEntity? entity = await ReadCachedAsync(
            BuildCacheKey("agent", tenantId, agentId),
            () => _agents.GetAsync(tenantId, agentId, cancellationToken),
            cached => cached.TenantId == tenantId && cached.AgentId == agentId,
            cancellationToken).ConfigureAwait(false);
        if (entity == null)
        {
            return null;
        }
        // 命中缓存后也要从同一份目录快照读取选用名单和资源范围，避免复用已撤销的授权。
        var sources = await _agents.ListAsync(tenantId, cancellationToken).ConfigureAwait(false);
        var current = sources.FirstOrDefault(source => source.AgentId == agentId)?.Config ?? entity.Config;
        var runtime = new AgentConfig
        {
            TurnBindings = LegacyBindings.FromAgents(sources),
            TenantId = entity.Config.TenantId,
            Instructions = entity.Config.Instructions,
            ContextPolicy = entity.Config.ContextPolicy,
            OpenCode = entity.Config.OpenCode,
            Mcp = current.Mcp,
            Skills = current.Skills,
            Rag = BuildRagView(agentId, current.Rag, sources)
        };
        await ResolveAgentSecretsAsync(new AgentConfigEntity { TenantId = tenantId, Config = runtime }, cancellationToken)
            .ConfigureAwait(false);
        return runtime;
    }

    internal static RagConfig BuildRagView(string agentId, RagConfig local, IReadOnlyList<AgentConfigEntity> sources)
    {
        var current = sources.FirstOrDefault(source => source.AgentId == agentId)?.Config.Rag ?? local;
        var candidates = current.Instances.Select(item => (SourceId: agentId, Item: item))
            .Concat(sources.Where(source => source.AgentId != agentId)
                .SelectMany(source => source.Config.Rag.Instances
                    .Select(item => (SourceId: source.AgentId, Item: item))))
            .Where(entry => entry.Item.IsAvailableTo(agentId, entry.SourceId));
        if (current.SelectedInstanceKeys is { } keys)
        {
            // 显式选用按来源区分同名实例。旧内联项仍受本 Agent 的总开关约束。
            var selected = keys.ToHashSet(StringComparer.Ordinal);
            var view = new RagConfig { SelectedInstanceKeys = [] };
            foreach (var (sourceId, item) in candidates)
            {
                if (selected.Count == 0) break;
                if (!item.Enabled || (item.AgentIds == null && !current.Enabled)) continue;
                string key = item.SelectionKey(sourceId);
                if (!selected.Remove(key)) continue;
                view.Instances.Add(item.Copy());
                view.SelectedInstanceKeys.Add(key);
            }
            view.Enabled = view.Instances.Count > 0;
            view.EnabledRagInstanceIds = [.. view.Instances.Select(item => item.Id).Distinct(StringComparer.OrdinalIgnoreCase)];
            return view;
        }

        var instances = candidates.Select(entry => entry.Item)
            .DistinctBy(item => item.Id, StringComparer.OrdinalIgnoreCase).ToList();
        if (current.Instances.All(item => item.AgentIds == null) && instances.All(item => item.AgentIds == null))
            return new RagConfig
            {
                Enabled = current.Enabled,
                EnabledRagInstanceIds = [.. current.EnabledRagInstanceIds],
                Instances = [.. current.Instances.Select(item => item.Copy())]
            };
        if (!current.Enabled)
            instances.RemoveAll(item => item.AgentIds == null);
        return new RagConfig
        {
            Enabled = instances.Any(item => item.Enabled),
            Instances = [.. instances.Select(item => item.Copy())],
            EnabledRagInstanceIds = instances.Where(item => item.Enabled).Select(item => item.Id).ToList()
        };
    }

    public async Task<IReadOnlyList<AgentSummary>> ListAgentsAsync(
        string tenantId, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<AgentConfigEntity> entities = await _agents
            .ListAsync(tenantId, cancellationToken).ConfigureAwait(false);
        return entities.Select(entity => new AgentSummary
        {
            TenantId = entity.TenantId,
            AgentId = entity.AgentId,
            Name = entity.Name,
            Description = entity.Description,
            Status = (int)entity.Status,
            CurrentVersion = entity.CurrentVersion,
            HasEmbeddedModel = entity.Config.OpenCode?.Model != null,
            DefaultLlmProfileId = entity.Config.OpenCode?.DefaultLlmProfileId
        }).ToArray();
    }

    internal async Task<AgentConfigEntity?> GetAgentAsync(
        string agentId, string tenantId, CancellationToken cancellationToken = default)
    {
        AgentConfigEntity? entity = await _agents
            .GetAsync(tenantId, agentId, cancellationToken).ConfigureAwait(false);
        if (entity != null)
        {
            await ResolveAgentSecretsAsync(entity, cancellationToken).ConfigureAwait(false);
        }
        return entity;
    }

    internal async Task<AgentConfigEntity?> SaveAgentAsync(
        string agentId, string tenantId, AgentConfigEntity entity, string? expectedVersion,
        CancellationToken cancellationToken = default)
    {
        await ProtectAgentSecretsAsync(entity, tenantId, cancellationToken).ConfigureAwait(false);
        entity.AgentId = agentId;
        entity.TenantId = tenantId;
        entity.Config.TenantId = tenantId;
        // 只补齐无租户的旧内联项，保存 Agent 时不能把已隔离的异租户记录改为本租户可用。
        foreach (McpServerConfig server in entity.Config.Mcp.Servers)
        {
            if (string.IsNullOrEmpty(server.TenantId))
                server.TenantId = tenantId;
        }
        // 用户、组、角色和租户按“或”匹配。仅为未设访问规则的实例补默认租户。
        foreach (RagInstanceConfig rag in entity.Config.Rag.Instances)
            if (rag.AllowedTenantIds.Count == 0 && rag.AllowedUserIds.Count == 0
                && rag.AllowedGroups.Count == 0 && rag.AllowedRoles.Count == 0)
                rag.AllowedTenantIds = [tenantId];
        foreach (SkillInstanceConfig skill in entity.Config.Skills.Instances)
        {
            if (string.IsNullOrEmpty(skill.TenantId))
                skill.TenantId = tenantId;
            if (skill.TenantId == tenantId && skill.AllowedTenantIds.Count == 0 && skill.AllowedUserIds.Count == 0
                && skill.AllowedGroups.Count == 0 && skill.AllowedRoles.Count == 0)
                skill.AllowedTenantIds = [tenantId];
        }

        AgentConfigEntity? saved = await _agents.UpsertAsync(
            tenantId, agentId, entity,
            string.IsNullOrWhiteSpace(expectedVersion) ? entity.CurrentVersion : expectedVersion,
            cancellationToken).ConfigureAwait(false);
        if (saved != null)
            await WriteCacheAsync(BuildCacheKey("agent", tenantId, agentId), saved).ConfigureAwait(false);
        return saved;
    }

    public async Task<IReadOnlyList<LlmProviderProfile>> ListAsync(
        string tenantId, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<LlmProviderProfile> profiles = await _models
            .ListAsync(tenantId, cancellationToken).ConfigureAwait(false);
        var resolved = new List<LlmProviderProfile>(profiles.Count);
        foreach (LlmProviderProfile profile in profiles)
        {
            resolved.Add(await ResolveLlmSecretAsync(profile, tenantId, cancellationToken).ConfigureAwait(false));
        }
        return resolved.AsReadOnly();
    }

    public async Task<LlmProviderProfile?> GetAsync(
        string tenantId, string profileId, CancellationToken cancellationToken = default)
    {
        LlmProviderProfile? profile = await ReadCachedAsync(
            BuildCacheKey("llm", tenantId, profileId),
            () => _models.GetAsync(tenantId, profileId, cancellationToken),
            cached => cached.TenantId == tenantId && cached.Id == profileId,
            cancellationToken).ConfigureAwait(false);
        if (profile != null)
        {
            profile = await ResolveLlmSecretAsync(profile, tenantId, cancellationToken).ConfigureAwait(false);
        }
        return profile;
    }

    // 新建不读取或继承同名配置的密钥。只有插入成功后才刷新缓存。
    internal async Task<LlmProviderProfile?> TryCreateLlmAsync(
        string id, LlmProviderProfile profile, string tenantId, CancellationToken cancellationToken = default)
    {
        LlmProviderProfile stored = CopyProfile(profile);
        stored.Id = id;
        stored.TenantId = tenantId;
        stored.ApiKey = string.IsNullOrWhiteSpace(profile.ApiKey) || profile.ApiKey.StartsWith("***", StringComparison.Ordinal)
            ? string.Empty : await _secrets.ProtectAsync(tenantId, profile.ApiKey, cancellationToken).ConfigureAwait(false);
        if (!await _models.TryCreateAsync(tenantId, stored, cancellationToken).ConfigureAwait(false))
            return null;
        await WriteCacheAsync(BuildCacheKey("llm", tenantId, stored.Id), stored).ConfigureAwait(false);
        return stored;
    }

    internal async Task<LlmProviderProfile> SaveLlmAsync(
        LlmProviderProfile profile, string tenantId, CancellationToken cancellationToken = default)
    {
        LlmProviderProfile? existing = await _models
            .GetAsync(tenantId, profile.Id, cancellationToken).ConfigureAwait(false);
        LlmProviderProfile toPersist = CopyProfile(profile);
        toPersist.TenantId = tenantId;
        if (IsKeyPlaceholder(toPersist.ApiKey))
        {
            if (existing != null && !CanReuseLlmKey(existing, toPersist))
                throw new AgentException(AgentErrorCode.InvalidRequest, EndpointKeyError);
            toPersist.ApiKey = existing?.ApiKey ?? string.Empty;
        }
        else
            toPersist.ApiKey = await _secrets
                .ProtectAsync(tenantId, toPersist.ApiKey, cancellationToken).ConfigureAwait(false);

        LlmProviderProfile saved = await _models
            .UpsertAsync(tenantId, toPersist.Id, toPersist, cancellationToken).ConfigureAwait(false);
        await WriteCacheAsync(BuildCacheKey("llm", tenantId, toPersist.Id), saved).ConfigureAwait(false);
        return await ResolveLlmSecretAsync(saved, tenantId, cancellationToken).ConfigureAwait(false);
    }

    internal const string EndpointKeyError = "模型服务地址已更改，请重新填写 API 密钥。";

    internal static bool IsKeyPlaceholder(string? key) =>
        string.IsNullOrWhiteSpace(key) || key.StartsWith("***", StringComparison.Ordinal);

    internal static bool CanReuseLlmKey(LlmProviderProfile stored, LlmProviderProfile requested) =>
        CanReuseModelKey(stored.ApiKey, stored.Endpoint, requested.Endpoint)
        || (stored.Format == ApiFormat.OpenAIImages && requested.Format == ApiFormat.OpenAIImages
            && OpenAIImagesEndpoint.TryGetBaseUrl(stored.Endpoint, out string? existing)
            && OpenAIImagesEndpoint.TryGetBaseUrl(requested.Endpoint, out string? proposed)
            && string.Equals(existing, proposed, StringComparison.Ordinal));

    // 仅忽略基地址末尾的斜杠。共享网关上的不同路径也可能对应不同服务。
    internal static bool CanReuseModelKey(string? key, string? stored, string? requested) =>
        string.IsNullOrWhiteSpace(key)
        || (!string.IsNullOrWhiteSpace(stored)
            && string.Equals(stored.TrimEnd('/'), requested?.TrimEnd('/'), StringComparison.Ordinal));

    private async Task ProtectAgentSecretsAsync(
        AgentConfigEntity entity,
        string tenantId,
        CancellationToken cancellationToken)
    {
        if (entity.Config.OpenCode.Model is { } model && !string.IsNullOrWhiteSpace(model.ApiKey)
            && !model.ApiKey.StartsWith("v1.", StringComparison.Ordinal))
        {
            model.ApiKey = await _secrets.ProtectAsync(tenantId, model.ApiKey, cancellationToken).ConfigureAwait(false);
        }
        foreach (RagInstanceConfig instance in entity.Config.Rag.Instances)
        {
            if (string.IsNullOrWhiteSpace(instance.ApiKey)
                || instance.ApiKey.StartsWith("v1.", StringComparison.Ordinal))
            {
                continue;
            }
            instance.ApiKey = await _secrets
                .ProtectAsync(tenantId, instance.ApiKey, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ResolveAgentSecretsAsync(
        AgentConfigEntity entity,
        CancellationToken cancellationToken)
    {
        if (entity.Config.OpenCode.Model is { } model && !string.IsNullOrWhiteSpace(model.ApiKey))
        {
            model.ApiKey = await _secrets.ResolveAsync(entity.TenantId, model.ApiKey, cancellationToken).ConfigureAwait(false) ?? string.Empty;
        }
        foreach (RagInstanceConfig instance in entity.Config.Rag.Instances)
        {
            if (string.IsNullOrWhiteSpace(instance.ApiKey))
            {
                continue;
            }
            instance.ApiKey = await _secrets
                .ResolveAsync(entity.TenantId, instance.ApiKey, cancellationToken)
                .ConfigureAwait(false) ?? string.Empty;
        }
    }

    private async Task<LlmProviderProfile> ResolveLlmSecretAsync(
        LlmProviderProfile profile,
        string tenantId,
        CancellationToken cancellationToken)
    {
        LlmProviderProfile resolved = CopyProfile(profile);
        if (!string.IsNullOrWhiteSpace(resolved.ApiKey))
        {
            resolved.ApiKey = await _secrets
                .ResolveAsync(tenantId, resolved.ApiKey, cancellationToken)
                .ConfigureAwait(false) ?? string.Empty;
        }
        return resolved;
    }

    private static LlmProviderProfile CopyProfile(LlmProviderProfile profile) => new()
    {
        TenantId = profile.TenantId,
        Id = profile.Id,
        Name = profile.Name,
        Format = profile.Format,
        ModelId = profile.ModelId,
        Endpoint = profile.Endpoint,
        ApiKey = profile.ApiKey,
        Temperature = profile.Temperature,
        ContextTokens = profile.ContextTokens,
        Modality = profile.Modality
    };

    internal async Task<bool> DeleteLlmAsync(
        string profileId, string tenantId, CancellationToken cancellationToken = default)
    {
        bool deleted = await _models.DeleteAsync(tenantId, profileId, cancellationToken).ConfigureAwait(false);
        if (_redis.IsAvailable)
        {
            try
            {
                await _redis.KeyDeleteAsync(BuildCacheKey("llm", tenantId, profileId)).ConfigureAwait(false);
            }
            catch (RedisException exception)
            {
                EngineLog.LlmConfigCacheEvictionFailed(_logger, exception, profileId);
            }
        }
        return deleted;
    }

    // A schema version prevents older cache payloads from dropping renamed fields.
    internal static string BuildCacheKey(string kind, string tenantId, string id) =>
        $"{kind}:config-cache:v2:{Uri.EscapeDataString(tenantId)}:{Uri.EscapeDataString(id)}";

    private async Task<T?> ReadCachedAsync<T>(
        string key, Func<Task<T?>> load, Func<T, bool> matches,
        CancellationToken cancellationToken) where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_redis.IsAvailable)
        {
            try
            {
                RedisValue value = await _redis.StringGetAsync(key).ConfigureAwait(false);
                if (!value.IsNullOrEmpty)
                {
                    T? cached = JsonSerializer.Deserialize<T>(value.ToString(), JsonOptions);
                    if (cached != null && matches(cached)) return cached;
                }
            }
            catch (Exception exception) when (exception is RedisException or JsonException or InvalidOperationException)
            {
                EngineLog.ConfigurationCacheFailed(_logger, "read", key, exception.GetType().Name);
            }
        }

        T? persisted = await load().ConfigureAwait(false);
        if (persisted != null) await WriteCacheAsync(key, persisted).ConfigureAwait(false);
        return persisted;
    }

    private async Task WriteCacheAsync<T>(string key, T value)
    {
        if (!_redis.IsAvailable) return;
        try
        {
            await _redis.StringSetAsync(key, JsonSerializer.Serialize(value, JsonOptions), _cacheTtl)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is RedisException or InvalidOperationException)
        {
            EngineLog.ConfigurationCacheFailed(_logger, "write", key, exception.GetType().Name);
        }
    }
}
