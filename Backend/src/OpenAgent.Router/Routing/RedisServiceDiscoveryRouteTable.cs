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
            EngineRegistryEntry[] eligibleEngines = Eligible(intent)
                .OrderBy(entry => entry.Load)
                .ThenBy(entry => entry.EngineId, StringComparer.Ordinal)
                .ToArray();

            if (eligibleEngines.Length == 0)
            {
                RouterLog.NoEligibleEngines(_logger, intent);
                return null;
            }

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

    private IEnumerable<EngineRegistryEntry> Eligible(string intent) =>
        _snapshotCache.Snapshot
            .Where(entry => SupportsIntent(entry.Intents, intent))
            .Where(entry => _healthTracker.IsAvailable(BuildEndpoint(entry)));

    // Only persist a deviation from the ordinary session hash on first binding.
    internal string? SelectOverflowEngine(string tenantId, string conversationId)
    {
        EngineRegistryEntry[] engines = Eligible("chat").ToArray();
        if (!engines.Any(e => e.Load >= FullLoad) || !engines.Any(e => e.Load < FullLoad)
            || SelectAffinityEngine(engines, tenantId, conversationId) is not { Load: >= FullLoad })
        {
            return null;
        }

        return SelectAffinityEngine(engines.Where(e => e.Load < FullLoad).ToArray(), tenantId, conversationId)?.EngineId;
    }

    internal string? BoundEndpoint(string? engineId, string? conversationId) =>
        engineId != null && Eligible("chat").FirstOrDefault(e => e.EngineId == engineId) is { } engine
            ? SelectedEndpoint(engine, "chat", conversationId) : null;

    private string SelectedEndpoint(EngineRegistryEntry engine, string intent, string? conversationId)
    {
        if (!string.IsNullOrWhiteSpace(conversationId))
        {
            RouterLog.SessionAffinityEngineSelected(_logger, engine.EngineId, conversationId);
        }

        string endpoint = BuildEndpoint(engine);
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
        string? targetEngineId;
        lock (_hashLock)
        {
            _hashRing.UpdateNodes(eligibleEngines.Select(entry => entry.EngineId));
            targetEngineId = _hashRing.GetNode(hashKey);
        }
        return eligibleEngines.FirstOrDefault(
            entry => string.Equals(entry.EngineId, targetEngineId, StringComparison.Ordinal));
    }

    private static bool SupportsIntent(IReadOnlyCollection<string> intents, string? requestedIntent) =>
        string.IsNullOrWhiteSpace(requestedIntent)
        || intents.Count == 0
        || intents.Contains(requestedIntent.Trim(), StringComparer.OrdinalIgnoreCase);

    private static string BuildEndpoint(EngineRegistryEntry entry) =>
        new UriBuilder("http", entry.Host, entry.Port).Uri.GetLeftPart(UriPartial.Authority);
}
