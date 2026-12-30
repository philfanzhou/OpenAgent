using System.Collections.Concurrent;
using System.Text.Json;
using OpenAgent.Contracts.Security;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Router.Models;
using OpenAgent.Router.Observability;
using StackExchange.Redis;

namespace OpenAgent.Router.Security;

internal sealed class AgentVisibilityService : IAgentAccessControl
{
    private readonly ILogger<AgentVisibilityService> _logger;
    private readonly IConnectionMultiplexer? _redis;
    private const int LookupBatchSize = 64;
    private static readonly TimeSpan SnapshotLifetime = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, AclSnapshot> _cache = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;
    private readonly IHttpContextAccessor? _http;
    private readonly IAgentAccessBoundary? _boundary;

    public AgentVisibilityService(
        ILogger<AgentVisibilityService> logger,
        IConnectionMultiplexer? redis = null,
        TimeProvider? clock = null, IHttpContextAccessor? http = null,
        IAgentAccessBoundary? boundary = null)
    {
        _logger = logger;
        _redis = redis;
        _http = http;
        _boundary = boundary;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<bool> IsAgentVisibleToUserAsync(string agentId, IAgentUserContext userContext, CancellationToken cancellationToken = default)
    {
        if (_boundary?.Allows(userContext, agentId) == false) return false;
        var acl = await GetAclEntryAsync(agentId, cancellationToken).ConfigureAwait(false);
        return await AllowsAsync(acl, userContext, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> AllowsAsync(
        AgentAclEntry? acl, IAgentUserContext userContext, CancellationToken cancellationToken)
    {
        if (acl == null)
        {
            return true;
        }

        bool allowed = IsAllowedForUser(acl, userContext);
        if (!allowed && !userContext.IsApiKey && !userContext.IsDelegated && acl.AllowedRoles.Count > 0
            && _http?.HttpContext is { } context && ReferenceEquals(context.Features.Get<IAgentUserContext>(), userContext))
        {
            var reader = context.RequestServices.GetRequiredService<EngineRoleReader>();
            var roles = await reader.ReadAsync(context, userContext, cancellationToken).ConfigureAwait(false);
            allowed = AnyCommon(acl.AllowedRoles, roles);
        }
        if (!allowed)
        {
            RouterMeter.RecordAclDenial();
        }

        return allowed;
    }

    public async Task<IReadOnlyList<AgentSummary>> GetAuthorizedAgentsAsync(
        IAgentUserContext userContext, IReadOnlyList<AgentSummary> agents, CancellationToken cancellationToken)
    {
        if (_redis == null && _boundary == null) return agents;
        HashSet<string> visible = new(StringComparer.Ordinal);
        AgentRoutingException? unavailable = null;
        var candidates = agents.Select(agent => agent.AgentId).Distinct(StringComparer.Ordinal)
            .Where(id => _boundary?.Allows(userContext, id) != false);
        foreach (string[] batch in candidates.Chunk(LookupBatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Pipeline single-key GETs only. MGET treats a wrong-type key as an unrestricted missing ACL.
            var entries = await Task.WhenAll(batch.Select(ReadEntryAsync)).ConfigureAwait(false);
            foreach (var (id, acl, failure) in entries)
            {
                if (failure != null)
                {
                    unavailable ??= failure;
                    RouterMeter.RecordAclDenial();
                    continue;
                }
                try
                {
                    // The scoped role reader and HttpContext must not be used concurrently.
                    if (await AllowsAsync(acl, userContext, cancellationToken).ConfigureAwait(false))
                        visible.Add(id);
                }
                catch (AgentRoutingException error) when (error.Code == RouterErrorCodes.AgentAuthorizationUnavailable)
                {
                    unavailable ??= error;
                    RouterMeter.RecordAclDenial();
                }
            }
        }
        if (unavailable != null)
        {
            if (visible.Count == 0) throw unavailable;
            RouterLog.PartialCatalog(_logger);
        }
        // Preserve the original order and duplicate entries for conflict detection.
        return agents.Where(agent => visible.Contains(agent.AgentId)).ToArray();

        async Task<(string Id, AgentAclEntry? Entry, AgentRoutingException? Error)> ReadEntryAsync(string id)
        {
            try
            {
                return (id, await GetAclEntryAsync(id, cancellationToken).ConfigureAwait(false), null);
            }
            catch (AgentRoutingException error) when (error.Code == RouterErrorCodes.AgentAuthorizationUnavailable)
            {
                return (id, null, error);
            }
        }
    }

    private async Task<AgentAclEntry?> GetAclEntryAsync(string agentId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_redis is null)
        {
            // Router can also run in the explicit no-Redis mode.
            return null;
        }

        long readStarted = _clock.GetTimestamp();
        if (_cache.TryGetValue(agentId, out AclSnapshot? cached)
            && _clock.GetElapsedTime(cached.ReadStarted, readStarted) < SnapshotLifetime)
        {
            return cached.Entry;
        }

        try
        {
            RedisValue value = await _redis.GetDatabase().StringGetAsync($"agent:acl:{agentId}")
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            AgentAclEntry? entry = value.IsNull ? null : JsonSerializer.Deserialize<AgentAclEntry>(value.ToString());
            if (!value.IsNull && (entry is null || entry.AllowedUserIds is null || entry.AllowedGroups is null
                || entry.AllowedTenantIds is null || entry.AllowedRoles is null))
            {
                throw new JsonException("Invalid Agent ACL record.");
            }
            AclSnapshot refreshed = new(entry, readStarted);
            return _cache.AddOrUpdate(agentId, refreshed,
                (_, current) => current.ReadStarted > readStarted ? current : refreshed).Entry;
        }
        catch (Exception error) when (error is RedisException or JsonException)
        {
            RouterLog.ReadAclEntryFailed(_logger, error, agentId);
            if (_cache.TryGetValue(agentId, out cached) && _clock.GetElapsedTime(cached.ReadStarted) < SnapshotLifetime)
            {
                return cached.Entry;
            }
            throw new AgentRoutingException(StatusCodes.Status503ServiceUnavailable,
                RouterErrorCodes.AgentAuthorizationUnavailable, "Agent authorization is temporarily unavailable");
        }
    }

    private sealed record AclSnapshot(AgentAclEntry? Entry, long ReadStarted);

    private static bool IsAllowedForUser(
        AgentAclEntry acl,
        IAgentUserContext userContext) =>
        acl.AllowedUserIds.Count == 0
            && acl.AllowedGroups.Count == 0
            && acl.AllowedTenantIds.Count == 0
            && acl.AllowedRoles.Count == 0
        || acl.AllowedUserIds.Contains(userContext.SsoIdentity?.Subject ?? userContext.UserId)
        || userContext.IsApiKey && userContext.Groups != null
            && AnyCommon(acl.AllowedGroups, userContext.Groups)
        || userContext.TenantId != null
            && acl.AllowedTenantIds.Contains(userContext.TenantId)
        || (userContext.IsApiKey || userContext.IsDelegated) && userContext.Roles != null
            && AnyCommon(acl.AllowedRoles, userContext.Roles);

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
}
