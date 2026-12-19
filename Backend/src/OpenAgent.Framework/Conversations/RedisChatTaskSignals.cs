using Microsoft.Extensions.Logging;
using OpenAgent.Contracts.Conversation;
using StackExchange.Redis;

namespace OpenAgent.Framework.Conversations;

internal sealed class RedisChatTaskSignals(IConnectionMultiplexer connection, ILogger<RedisChatTaskSignals> logger)
    : IChatTaskSignals
{
    // TurnId is a server-generated globally unique key. The endpoint checks full ownership in PostgreSQL.
    private static RedisKey Signal(ChatTaskKey key) => "openagent:task:" + key.TurnId;
    private readonly IDatabase _db = connection.GetDatabase();

    public async Task<bool?> ReadStopAsync(ChatTaskKey key, CancellationToken ct)
    {
        RedisValue value = await _db.StringGetAsync(Signal(key)).WaitAsync(ct).ConfigureAwait(false);
        return value.IsNull ? null : value == "stop";
    }

    public Task<bool> RequestStopAsync(ChatTaskKey key, CancellationToken ct) =>
        _db.StringSetAsync(Signal(key), "stop", keepTtl: true, when: When.Exists).WaitAsync(ct);

    public async Task WatchAsync(ChatTaskKey key, Action stop, CancellationToken ct)
    {
        // Atomically refresh the presence without overwriting a concurrent stop.
        const string pulse = """
            local state = redis.call('GET', KEYS[1]) or 'live'
            redis.call('SET', KEYS[1], state, 'EX', 30)
            return state
            """;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        try
        {
            do
            {
                try
                {
                    var state = await _db.ScriptEvaluateAsync(pulse, [Signal(key)]).WaitAsync(ct).ConfigureAwait(false);
                    if ((string?)state == "stop") { stop(); return; }
                }
                catch (Exception error) when (error is RedisException or TimeoutException or ObjectDisposedException)
                {
                    logger.LogWarning("Task heartbeat unavailable ({ErrorType}).", error.GetType().Name);
                }
            } while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}
