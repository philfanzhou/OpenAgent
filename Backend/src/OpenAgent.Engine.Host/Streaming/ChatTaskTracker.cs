using System.Runtime.CompilerServices;
using System.Threading.Channels;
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
        // Intermediate states may be coalesced. A slow index must not delay delivery of a stream frame.
        var changes = Channel.CreateBounded<(string State, string? Approval)>(new BoundedChannelOptions(1)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
        });
        HashSet<string> waiting = new(StringComparer.Ordinal);
        using var lifetime = new CancellationTokenSource();
        Task? watch = null;
        Task? projection = null;
        string terminal = "cancelled";
        try
        {
            await using var stream = events.GetAsyncEnumerator(ct);
            while (true)
            {
                try
                {
                    if (!await stream.MoveNextAsync().ConfigureAwait(false))
                    {
                        terminal = "completed";
                        yield break;
                    }
                }
                catch (Exception error)
                {
                    terminal = error is OperationCanceledException ? "cancelled" : "failed";
                    throw;
                }

                var item = stream.Current;
                if (projection == null)
                {
                    // Resolve the task only after the executor has validated the request.
                    string query = request.Query ?? "";
                    int length = Math.Min(100, query.Length);
                    if (length > 0 && char.IsHighSurrogate(query[length - 1])) length--;
                    var task = new ChatTaskStart(key, DateTimeOffset.UtcNow, query[..length].Replace('\0', ' '),
                        item.ResolvedAgentId ?? request.AgentId ?? "default", request.TraceId);
                    watch = signals?.WatchAsync(key, () => runs.StopExact(key), ct, lifetime.Token);
                    projection = ProjectAsync(task, item.Status == "queued" ? "queued" : "running");
                }
                else if (item.Type == AgentStreamEventType.ExecutionStatus
                    || (item.Type == AgentStreamEventType.ApprovalRequested && item.ApprovalId != null && waiting.Add(item.ApprovalId))
                    || (item.Type == AgentStreamEventType.ApprovalResolved && item.ApprovalId != null && waiting.Remove(item.ApprovalId)))
                {
                    string state = waiting.Count > 0 ? "waiting_approval" : item.Status == "queued" ? "queued" : "running";
                    changes.Writer.TryWrite((state, waiting.FirstOrDefault()));
                }
                yield return item;
            }
        }
        finally
        {
            changes.Writer.TryComplete();
            try
            {
                if (projection != null) await projection.ConfigureAwait(false);
            }
            finally
            {
                lifetime.Cancel();
                if (watch != null)
                {
                    try { await watch.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                    catch (Exception error)
                    {
                        logger.LogWarning("Task signals unavailable ({ErrorType}).", error.GetType().Name);
                    }
                }
            }
        }

        async Task ProjectAsync(ChatTaskStart task, string initial)
        {
            bool started = await SaveAsync(token => store.StartAsync(task, initial, token)).ConfigureAwait(false);
            if (!started)
                await SaveAsync(token => store.StartAsync(task, initial, token)).ConfigureAwait(false);
            await foreach (var change in changes.Reader.ReadAllAsync().ConfigureAwait(false))
                await SaveAsync(token => store.UpdateAsync(key, change.State, change.Approval, false, token)).ConfigureAwait(false);

            // Even if the INSERT timed out, it may have committed.
            await SaveAsync(token => store.UpdateAsync(key, terminal, null, true, token)).ConfigureAwait(false);
        }
    }

    private async Task<bool> SaveAsync(Func<CancellationToken, Task> save)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await save(timeout.Token).ConfigureAwait(false); return true; }
        catch (Exception error)
        {
            logger.LogWarning("Chat task projection unavailable ({ErrorType}).", error.GetType().Name);
            return false;
        }
    }
}
