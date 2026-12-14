using System.Runtime.CompilerServices;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Requests;

namespace OpenAgent.Engine.Host.Streaming;

/// <summary>Project only accepted conversation streams. Index outages must not repeat or fail chat execution.</summary>
internal sealed class ChatTaskTracker(IChatTaskStore store, ILogger<ChatTaskTracker> logger)
{
    internal async IAsyncEnumerable<AgentStreamEvent> TrackAsync(
        ChatTaskKey key, AgentRequest request, IAsyncEnumerable<AgentStreamEvent> events,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var title = request.Query.Length > 100 ? request.Query[..100] : request.Query;
        var task = new ChatTaskStart(key, DateTimeOffset.UtcNow, title.Replace('\0', ' '),
            request.AgentId ?? "default", request.TraceId);
        var waiting = new HashSet<string>(StringComparer.Ordinal);
        bool started = false;
        await using var stream = events.GetAsyncEnumerator(ct);
        while (true)
        {
            bool available;
            try
            {
                available = await stream.MoveNextAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                if (started)
                {
                    string state = error is OperationCanceledException ? "cancelled" : "failed";
                    await SaveAsync(token => store.UpdateAsync(key, state, null, true, token)).ConfigureAwait(false);
                }
                throw;
            }
            if (!available)
            {
                if (started)
                    await SaveAsync(token => store.UpdateAsync(key, "completed", null, true, token)).ConfigureAwait(false);
                yield break;
            }

            var item = stream.Current;
            if (!started)
            {
                // The executor yields its first frame only after identity, model and admission checks.
                string state = item.Status == "queued" ? "queued" : "running";
                await SaveAsync(token => store.StartAsync(task, state, token)).ConfigureAwait(false);
                started = true;
            }
            else if (item.Type == AgentStreamEventType.ExecutionStatus
                || (item.Type == AgentStreamEventType.ApprovalRequested && item.ApprovalId != null && waiting.Add(item.ApprovalId))
                || (item.Type == AgentStreamEventType.ApprovalResolved && item.ApprovalId != null && waiting.Remove(item.ApprovalId)))
            {
                string state = waiting.Count > 0 ? "waiting_approval" : "running";
                await SaveAsync(token => store.UpdateAsync(key, state, waiting.FirstOrDefault(), false, token)).ConfigureAwait(false);
            }
            yield return item;
        }
    }

    private async Task SaveAsync(Func<CancellationToken, Task> save)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await save(timeout.Token).ConfigureAwait(false); }
        catch (Exception error)
        {
            logger.LogWarning("Chat task projection unavailable ({ErrorType}).", error.GetType().Name);
        }
    }
}

/// <summary>One batched lease renewal per busy Engine. Only an exact live run reference can be cancelled.</summary>
internal sealed class ChatTaskHeartbeat(ConversationRunRegistry runs, IChatTaskStore store,
    ILogger<ChatTaskHeartbeat> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                var requests = await store.HeartbeatAsync(runs.InstanceId, runs.ActiveTurns(), stoppingToken).ConfigureAwait(false);
                foreach (var request in requests) runs.StopExact(request);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Task heartbeat unavailable ({ErrorType}).", error.GetType().Name);
            }
        }
    }
}
