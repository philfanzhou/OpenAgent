using OpenAgent.Contracts.Routing;
using OpenAgent.Router.Observability;

namespace OpenAgent.Router;

internal sealed class RedisServiceDiscoveryRouteTable : IRouteTable
{
    private const int FullLoad = 100;
    private readonly EngineRegistrySnapshotCache _snapshotCache;
    private readonly ILogger<RedisServiceDiscoveryRouteTable> _logger;
    private readonly IConsistentHashRing _hashRing;
    private readonly IEndpointHealthTracker _healthTracker;
    private readonly object _hashLock = new();

    public RedisServiceDiscoveryRouteTable(
        EngineRegistrySnapshotCache snapshotCache,
        ILogger<RedisServiceDiscoveryRouteTable> logger,
        IConsistentHashRing hashRing,
        IEndpointHealthTracker healthTracker)
    {
        _snapshotCache = snapshotCache;
        _logger = logger;
        _hashRing = hashRing;
        _healthTracker = healthTracker;
    }

    public string? GetTargetEndpoint(string intent)
    {
        return GetTargetEndpoint(intent, tenantId: null, conversationId: null);
    }

    public string? GetTargetEndpoint(string intent, string? tenantId, string? conversationId)
    {
        try
        {
            List<EngineRegistryEntry> eligibleEngines = Eligible(intent);
            if (eligibleEngines.Count == 0)
            {
                RouterLog.NoEligibleEngines(_logger, intent);
                return null;
            }

            eligibleEngines.Sort(EngineLoadComparer.Instance);
            EngineRegistryEntry? selectedEngine = SelectAffinityEngine(
                eligibleEngines, tenantId, conversationId) ?? eligibleEngines[0];
            return SelectedEndpoint(selectedEngine, intent, conversationId);
        }
        catch (Exception ex)
        {
            RouterLog.DiscoveryUnexpectedError(_logger, ex);
            RouterMeter.RecordDiscoverySelection(intent, "error");
            return null;
        }
    }

    private List<EngineRegistryEntry> Eligible(string intent)
    {
        string? normalizedIntent = string.IsNullOrWhiteSpace(intent) ? null : intent.Trim();
        List<EngineRegistryEntry> result = [];
        foreach (EngineRegistryEntry entry in _snapshotCache.Snapshot)
        {
            if (SupportsIntent(entry.Intents, normalizedIntent)
                && _healthTracker.IsAvailable(entry.Endpoint))
            {
                result.Add(entry);
            }
        }

        return result;
    }

    // Only persist a deviation from the ordinary session hash on first binding.
    internal string? SelectOverflowEngine(string tenantId, string conversationId)
    {
        List<EngineRegistryEntry> engines = Eligible("chat");
        bool hasFull = false;
        bool hasUnderFull = false;
        for (int i = 0; i < engines.Count; i++)
        {
            if (engines[i].Load >= FullLoad) hasFull = true;
            else hasUnderFull = true;
        }

        if (!hasFull || !hasUnderFull
            || SelectAffinityEngine(engines, tenantId, conversationId) is not { Load: >= FullLoad })
        {
            return null;
        }

        List<EngineRegistryEntry> underFull = [];
        for (int i = 0; i < engines.Count; i++)
        {
            if (engines[i].Load < FullLoad) underFull.Add(engines[i]);
        }

        return SelectAffinityEngine(underFull, tenantId, conversationId)?.EngineId;
    }

    internal string? BoundEndpoint(string? engineId, string? conversationId)
    {
        if (engineId == null) return null;
        foreach (EngineRegistryEntry entry in _snapshotCache.Snapshot)
        {
            if (SupportsIntent(entry.Intents, "chat")
                && _healthTracker.IsAvailable(entry.Endpoint)
                && entry.EngineId == engineId)
            {
                return SelectedEndpoint(entry, "chat", conversationId);
            }
        }

        return null;
    }

    private string SelectedEndpoint(EngineRegistryEntry engine, string intent, string? conversationId)
    {
        if (!string.IsNullOrWhiteSpace(conversationId))
        {
            RouterLog.SessionAffinityEngineSelected(_logger, engine.EngineId, conversationId);
        }

        string endpoint = engine.Endpoint;
        RouterLog.EngineSelected(_logger, engine.EngineId, endpoint, engine.Load);
        RouterMeter.RecordDiscoverySelection(intent, "dynamic");
        return endpoint;
    }

    private EngineRegistryEntry? SelectAffinityEngine(
        IReadOnlyList<EngineRegistryEntry> eligibleEngines,
        string? tenantId,
        string? conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId))
        {
            return null;
        }

        string hashKey = string.IsNullOrWhiteSpace(tenantId)
            ? conversationId
            : $"{tenantId}:{conversationId}";
        List<string> nodeIds = new(eligibleEngines.Count);
        for (int i = 0; i < eligibleEngines.Count; i++)
        {
            nodeIds.Add(eligibleEngines[i].EngineId);
        }

        string? targetEngineId;
        lock (_hashLock)
        {
            _hashRing.UpdateNodes(nodeIds);
            targetEngineId = _hashRing.GetNode(hashKey);
        }

        for (int i = 0; i < eligibleEngines.Count; i++)
        {
            if (string.Equals(eligibleEngines[i].EngineId, targetEngineId, StringComparison.Ordinal))
            {
                return eligibleEngines[i];
            }
        }

        return null;
    }

    private static bool SupportsIntent(string[] intents, string? normalizedIntent)
    {
        if (normalizedIntent == null || intents.Length == 0) return true;
        for (int i = 0; i < intents.Length; i++)
        {
            if (string.Equals(intents[i], normalizedIntent, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class EngineLoadComparer : IComparer<EngineRegistryEntry>
    {
        internal static readonly EngineLoadComparer Instance = new();

        public int Compare(EngineRegistryEntry? x, EngineRegistryEntry? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;
            int byLoad = x.Load.CompareTo(y.Load);
            return byLoad != 0 ? byLoad : StringComparer.Ordinal.Compare(x.EngineId, y.EngineId);
        }
    }
}
