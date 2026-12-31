using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenAgent.Contracts.Conversation;
using StackExchange.Redis;

namespace OpenAgent.Framework.Conversations;

internal sealed class RedisChatTaskSignals(IConnectionMultiplexer connection, ILogger<RedisChatTaskSignals> logger)
    : IChatTaskSignals
{
    // Keep one owner's keys in the same Redis Cluster slot for MGET.
    internal static RedisKey Signal(ChatTaskKey key)
    {
        static string Digest(string first, string second) =>
            Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { first, second })));
        return $"openagent:task:{{{Digest(key.TenantId, key.UserId)}}}:{Digest(key.ConversationId, key.TurnId)}";
    }

    // The stop intent and presence must share a cluster slot, but not an expiry.
    private static RedisKey[] SignalKeys(ChatTaskKey key)
    {
        var signal = Signal(key);
        return [signal, signal.Append(":stop")];
    }

    private readonly IDatabase _db = connection.GetDatabase();

    public async Task<ChatTaskSignal[]> ReadAsync(IReadOnlyList<ChatTaskKey> keys, CancellationToken ct)
    {
        var result = new ChatTaskSignal[keys.Count];
        int offset = 0;
        try
        {
            foreach (var batch in keys.Select(Signal).Chunk(128))
            {
                ct.ThrowIfCancellationRequested();
                var values = await _db.StringGetAsync(batch).WaitAsync(ct).ConfigureAwait(false);
                foreach (var value in values)
                    result[offset++] = value.IsNull ? ChatTaskSignal.Missing
                        : value == "stop" ? ChatTaskSignal.Stopping : ChatTaskSignal.Live;
            }
        }
        catch (Exception error) when (Unavailable(error))
        {
            Array.Fill(result, ChatTaskSignal.Unavailable, offset, result.Length - offset);
        }
        return result;
    }

    public async Task<ChatTaskSignal> RequestStopAsync(ChatTaskKey key, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            const string requestStop = """
                if redis.call('EXISTS', KEYS[1]) == 0 then return 0 end
                redis.call('SET', KEYS[2], 'stop', 'EX', ARGV[1])
                redis.call('SET', KEYS[1], 'stop', 'KEEPTTL')
                return 1
                """;
            var sent = await _db.ScriptEvaluateAsync(requestStop, SignalKeys(key),
                [(long)ExecutionRecoveryWindow.MaxAge.TotalSeconds]).WaitAsync(ct).ConfigureAwait(false);
            return (long)sent == 1 ? ChatTaskSignal.Stopping : ChatTaskSignal.Missing;
        }
        catch (Exception error) when (Unavailable(error))
        {
            return ChatTaskSignal.Unavailable;
        }
    }

    public async Task WatchAsync(ChatTaskKey key, Action stop, CancellationToken execution, CancellationToken ct)
    {
        using var running = CancellationTokenSource.CreateLinkedTokenSource(execution, ct);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        while (!ct.IsCancellationRequested)
        {
            bool stopping = execution.IsCancellationRequested;
            var token = stopping ? ct : running.Token;
            try
            {
                if (await PulseAsync(key, stopping, token).ConfigureAwait(false)) stop();
                await timer.WaitForNextTickAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    private async Task<bool> PulseAsync(ChatTaskKey key, bool stopping, CancellationToken ct)
    {
        const string pulse = """
            local state = redis.call('GET', KEYS[1]) or redis.call('GET', KEYS[2]) or 'live'
            redis.call('SET', KEYS[1], state, 'EX', 30)
            return state
            """;
        try
        {
            if (stopping)
            {
                await _db.StringSetAsync(Signal(key), "stop", TimeSpan.FromSeconds(30)).WaitAsync(ct).ConfigureAwait(false);
                return false;
            }
            var state = await _db.ScriptEvaluateAsync(pulse, SignalKeys(key)).WaitAsync(ct).ConfigureAwait(false);
            return (string?)state == "stop";
        }
        catch (Exception error) when (Unavailable(error))
        {
            return false;
        }
    }

    private bool Unavailable(Exception error)
    {
        if (error is not (RedisException or TimeoutException or ObjectDisposedException)) return false;
        logger.LogWarning("Task signals unavailable ({ErrorType}).", error.GetType().Name);
        return true;
    }
}
