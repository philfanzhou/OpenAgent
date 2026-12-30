using Microsoft.Extensions.Logging;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;
using OpenAgent.Contracts.Security;
using OpenAgent.Contracts.Capabilities;

namespace OpenAgent.Capabilities.Rag;

internal sealed class RagService(
    IHttpClientFactory httpClientFactory,
    IRagRegistry ragRegistry,
    IEnumerable<IRagAdapter> adapters,
    IAgentSecretResolver? secrets = null,
    ILogger<RagService>? logger = null) : IRagService
{
    /// <summary>Metadata and ACL filter key that carries the tenant identifier.</summary>
    private const string TenantIdKey = "tenant_id";

    private readonly ILogger<RagService> _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<RagService>.Instance;
    public async Task IndexDocumentAsync(
        string content,
        Dictionary<string, object>? metadata,
        string? ragInstanceId,
        RagConfig ragConfig,
        IAgentUserContext userContext,
        CancellationToken cancellationToken = default)
    {
        List<RagInstanceConfig> configs = GetAllowedRagConfigs(userContext, ragConfig);

        if (configs.Count == 0)
        {
            return;
        }

        List<RagInstanceConfig> targetConfigs = configs;
        if (!string.IsNullOrEmpty(ragInstanceId))
        {
            List<RagInstanceConfig> matched = [];
            foreach (RagInstanceConfig config in configs)
            {
                if (config.Id == ragInstanceId) matched.Add(config);
            }
            targetConfigs = matched;
            if (targetConfigs.Count == 0)
            {
                return;
            }
        }

        var enrichedMetadata = EnrichMetadata(metadata, userContext);

        foreach (RagInstanceConfig config in targetConfigs)
        {
            RagInstanceConfig resolved = await ResolveSecretAsync(
                    config,
                    userContext.TenantId,
                    cancellationToken)
                .ConfigureAwait(false);
            await IndexToExternalAsync(content, enrichedMetadata, resolved, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public async Task<List<string>> SearchAsync(
        string query,
        int limit,
        RagConfig ragConfig,
        IAgentUserContext userContext,
        CancellationToken cancellationToken = default)
    {
        var results = await SearchDetailedAsync(
            query,
            limit,
            ragConfig,
            userContext,
            cancellationToken).ConfigureAwait(false);
        List<string> contents = new(results.Count);
        foreach (SearchResult result in results) contents.Add(result.Content);
        return contents;
    }

    public async Task<List<SearchResult>> SearchDetailedAsync(
        string query,
        int limit,
        RagConfig ragConfig,
        IAgentUserContext userContext,
        CancellationToken cancellationToken = default)
    {
        List<RagInstanceConfig> configs = GetAllowedRagConfigs(userContext, ragConfig);

        if (configs.Count == 0)
        {
            return new List<SearchResult>();
        }

        var allResults = new List<SearchResult>();

        foreach (RagInstanceConfig config in configs)
        {
            RagInstanceConfig resolved = await ResolveSecretAsync(
                    config,
                    userContext.TenantId,
                    cancellationToken)
                .ConfigureAwait(false);
            List<SearchResult> instanceResults = await SearchExternalDetailedAsync(
                query,
                limit,
                resolved,
                userContext,
                cancellationToken).ConfigureAwait(false);
            allResults.AddRange(instanceResults);
        }

        return allResults
            .OrderByDescending(r => r.RelevanceScore)
            .Take(limit)
            .ToList();
    }

    private async Task<RagInstanceConfig> ResolveSecretAsync(
        RagInstanceConfig config,
        string? tenantId,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(config.ApiKey)
            || string.IsNullOrWhiteSpace(config.ApiKeySecretRef))
        {
            return config;
        }

        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new InvalidOperationException("TenantId is required to resolve a RAG secret.");
        }

        if (secrets == null)
        {
            throw new InvalidOperationException("A secret resolver is required for RAG secret references.");
        }

        string apiKey = await secrets.ResolveAsync(
                tenantId,
                config.ApiKeySecretRef,
                cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"RAG secret reference '{config.ApiKeySecretRef}' is not configured for tenant '{tenantId}'.");
        return new RagInstanceConfig
        {
            Id = config.Id,
            Name = config.Name,
            Enabled = config.Enabled,
            Type = config.Type,
            CollectionName = config.CollectionName,
            ApiEndpoint = config.ApiEndpoint,
            ApiKeySecretRef = config.ApiKeySecretRef,
            ApiKey = apiKey,
            AdapterConfig = config.AdapterConfig,
            AllowedUserIds = [.. config.AllowedUserIds],
            AllowedGroups = [.. config.AllowedGroups],
            AllowedTenantIds = [.. config.AllowedTenantIds],
            AllowedRoles = [.. config.AllowedRoles]
        };
    }

    private List<RagInstanceConfig> GetAllowedRagConfigs(
        IAgentUserContext userContext,
        RagConfig ragConfig)
    {
        // 显式选用的实例已由配置服务按来源和授权筛选，不能再按旧 ID 从注册表补回。
        if (ragConfig.SelectedInstanceKeys is { Count: 0 }) return [];
        var instances = new List<RagInstanceConfig>();

        if (ragConfig.Instances is { Count: > 0 })
        {
            instances.AddRange(ragConfig.Instances);
        }
        else if (ragConfig.SelectedInstanceKeys == null && ragConfig.EnabledRagInstanceIds is { Count: > 0 })
        {
            var allInstances = ragRegistry.GetAllInstances();
            var enabledSet = new HashSet<string>(ragConfig.EnabledRagInstanceIds, StringComparer.OrdinalIgnoreCase);
            foreach (RagInstanceConfig instance in allInstances)
            {
                if (enabledSet.Contains(instance.Id)) instances.Add(instance);
            }
        }

        List<RagInstanceConfig> allowed = new(instances.Count);
        foreach (RagInstanceConfig instance in instances)
        {
            if (instance.Enabled && IsAllowedForUser(instance, userContext)) allowed.Add(instance);
        }
        return allowed;
    }

    private bool IsAllowedForUser(RagInstanceConfig config, IAgentUserContext? userContext)
    {
        if (config.AllowedUserIds.Count == 0 && config.AllowedGroups.Count == 0 && config.AllowedTenantIds.Count == 0 && config.AllowedRoles.Count == 0)
        {
            return true;
        }

        if (userContext == null)
        {
            return false;
        }

        // Match the Router ACL. Channel UserId identifies storage, not the employee.
        if (config.AllowedUserIds.Contains(userContext.SsoIdentity?.Subject ?? userContext.UserId))
        {
            return true;
        }

        if (config.AllowedGroups.Count > 0 && userContext.Groups != null && AnyCommon(config.AllowedGroups, userContext.Groups))
        {
            return true;
        }

        if (config.AllowedTenantIds.Count > 0 && userContext.TenantId != null && config.AllowedTenantIds.Contains(userContext.TenantId))
        {
            return true;
        }

        if (config.AllowedRoles.Count > 0 && userContext.Roles != null && AnyCommon(config.AllowedRoles, userContext.Roles))
        {
            return true;
        }

        return false;
    }

    private static bool AnyCommon(List<string> allowed, IReadOnlyList<string> candidates)
    {
        for (int i = 0; i < allowed.Count; i++)
        {
            string allowedValue = allowed[i];
            for (int j = 0; j < candidates.Count; j++)
            {
                if (string.Equals(allowedValue, candidates[j], StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private async Task IndexToExternalAsync(string content, Dictionary<string, object> metadata, RagInstanceConfig config, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(config.ApiEndpoint))
        {
            return;
        }

        try
        {
            IRagAdapter? adapter = GetAdapter(config);
            if (adapter == null)
            {
                return;
            }

            HttpClient client = httpClientFactory.CreateClient();

            using HttpRequestMessage? request = adapter.BuildIndexRequest(config, content, metadata);
            if (request == null)
            {
                return;
            }

            using HttpResponseMessage response = await client.SendAsync(request, cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // 索引失败绝不能静默：否则知识库缺数据完全无法察觉。
            _logger.LogWarning(exception, "RAG index failed for instance '{InstanceId}' ({Endpoint}). ErrorType={ErrorType}",
                config.Id, config.ApiEndpoint, exception.GetType().Name);
        }
    }

    private async Task<List<SearchResult>> SearchExternalDetailedAsync(
        string query,
        int limit,
        RagInstanceConfig config,
        IAgentUserContext userContext,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(config.ApiEndpoint))
        {
            return new List<SearchResult>();
        }

        try
        {
            IRagAdapter? adapter = GetAdapter(config);
            if (adapter == null)
            {
                return new List<SearchResult>();
            }

            HttpClient client = httpClientFactory.CreateClient();
            Dictionary<string, object> filters = BuildAclFilters(userContext);

            using HttpRequestMessage request = adapter.BuildSearchRequest(config, query, limit, filters);
            using HttpResponseMessage response = await client.SendAsync(request, cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            return adapter.ParseSearchResponse(config, response);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // 检索失败降级为"零结果"，但必须留痕：否则 Agent 会在无资料状态下自信作答且不可诊断。
            _logger.LogWarning(exception, "RAG search failed for instance '{InstanceId}' ({Endpoint}). ErrorType={ErrorType}",
                config.Id, config.ApiEndpoint, exception.GetType().Name);
            return new List<SearchResult>();
        }
    }

    private IRagAdapter? GetAdapter(RagInstanceConfig config)
    {
        foreach (IRagAdapter adapter in adapters)
        {
            if (adapter.CanHandle(config)) return adapter;
        }

        return null;
    }

    private static Dictionary<string, object> EnrichMetadata(Dictionary<string, object>? metadata, IAgentUserContext? userContext)
    {
        var enriched = metadata ?? new Dictionary<string, object>();

        enriched["indexed_at"] = DateTime.UtcNow.ToString("O");
        enriched["indexed_by"] = userContext?.UserId ?? "Agent.Engine";

        if (!enriched.ContainsKey(TenantIdKey))
        {
            enriched[TenantIdKey] = userContext?.TenantId ?? "default";
        }

        return enriched;
    }

    private static Dictionary<string, object> BuildAclFilters(IAgentUserContext? userContext)
    {
        var filters = new Dictionary<string, object>();

        if (userContext?.TenantId != null)
        {
            filters[TenantIdKey] = userContext.TenantId;
        }
        else
        {
            filters[TenantIdKey] = "default";
        }

        return filters;
    }
}
