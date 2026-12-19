using System.Runtime.CompilerServices;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Requests;

namespace OpenAgent.Engine.Host.Streaming;

/// <summary>Project only accepted conversation streams. Index outages must not repeat or fail chat execution.</summary>
internal sealed class ChatTaskTracker(IChatTaskStore store, ILogger<ChatTaskTracker> logger,
    ConversationRunRegistry runs, IChatTaskSignals? signals = null)
{
    internal async IAsyncEnumerable<AgentStreamEvent> TrackAsync(
        ChatTaskKey key, AgentRequest request, IAsyncEnumerable<AgentStreamEvent> events,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var title = request.Query.Length > 100 ? request.Query[..100] : request.Query;
        var task = new ChatTaskStart(key, DateTimeOffset.UtcNow, title.Replace('\0', ' '),
            request.AgentId ?? "default", request.TraceId);
        var waiting = new HashSet<string>(StringComparer.Ordinal);
        await using var stream = events.GetAsyncEnumerator(ct);
        // First frame follows authentication, model selection and admission.
        if (!await stream.MoveNextAsync().ConfigureAwait(false)) yield break;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? watch = signals?.WatchAsync(key, () => runs.StopExact(key), lifetime.Token);
        string terminal = "cancelled";
        try
        {
            string initial = stream.Current.Status == "queued" ? "queued" : "running";
            await SaveAsync(token => store.StartAsync(task, initial, token)).ConfigureAwait(false);
            while (true)
            {
                yield return stream.Current;
                bool available;
                try { available = await stream.MoveNextAsync().ConfigureAwait(false); }
                catch (Exception error)
                {
                    terminal = error is OperationCanceledException ? "cancelled" : "failed";
                    throw;
                }
                if (!available) { terminal = "completed"; yield break; }
                var item = stream.Current;
                if (item.Type == AgentStreamEventType.ExecutionStatus
                    || (item.Type == AgentStreamEventType.ApprovalRequested && item.ApprovalId != null && waiting.Add(item.ApprovalId))
                    || (item.Type == AgentStreamEventType.ApprovalResolved && item.ApprovalId != null && waiting.Remove(item.ApprovalId)))
                {
                    string state = waiting.Count > 0 ? "waiting_approval" : item.Status == "queued" ? "queued" : "running";
                    await SaveAsync(token => store.UpdateAsync(key, state, waiting.FirstOrDefault(), false, token)).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            lifetime.Cancel();
            await SaveAsync(token => store.UpdateAsync(key, terminal, null, true, token)).ConfigureAwait(false);
            if (watch != null) await watch.ConfigureAwait(false);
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

/// <summary>After migration and before accepting requests, close expired rows only.</summary>
internal sealed class ChatTaskStartupRecovery(IChatTaskStore store, ILogger<ChatTaskStartupRecovery> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try { await store.InterruptUnfinishedAsync(timeout.Token).ConfigureAwait(false); }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            // The history projection must not prevent ordinary chat from starting.
            logger.LogWarning("Chat task startup recovery unavailable ({ErrorType}).", error.GetType().Name);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
