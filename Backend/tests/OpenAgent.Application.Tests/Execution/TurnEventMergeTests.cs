using System.Runtime.CompilerServices;
using System.Threading.Channels;
using OpenAgent.Application.Execution;
using OpenAgent.Contracts.Requests;
using Xunit;

namespace OpenAgent.Application.Tests.Execution;

public sealed class TurnEventMergeTests
{
    [Fact]
    public async Task Cancellation_WaitsForDriverCleanupBeforeDisposal()
    {
        using CancellationTokenSource stop = new();
        Channel<AgentStreamEvent> channel = Channel.CreateUnbounded<AgentStreamEvent>();
        TaskCompletionSource cleanupStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool exited = false;

        async IAsyncEnumerable<AgentStreamEvent> Driver([EnumeratorCancellation] CancellationToken token)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, token);
                yield break;
            }
            finally
            {
                cleanupStarted.SetResult();
                await release.Task;
                exited = true;
            }
        }

        await using IAsyncEnumerator<AgentStreamEvent> events = TurnEventMerge
            .MergeAsync(Driver, channel.Reader, stop.Token).GetAsyncEnumerator();
        Task<bool> move = events.MoveNextAsync().AsTask();
        stop.Cancel();
        await cleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.False(move.IsCompleted);
        }
        finally
        {
            release.SetResult();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => move);
        Assert.True(exited);
    }

    [Fact]
    public async Task DisposeAfterApproval_CancelsAndAwaitsPendingDriver()
    {
        Channel<AgentStreamEvent> channel = Channel.CreateUnbounded<AgentStreamEvent>();
        AgentStreamEvent approval = new() { Type = AgentStreamEventType.ApprovalRequested };
        channel.Writer.TryWrite(approval);
        bool exited = false;

        async IAsyncEnumerable<AgentStreamEvent> Driver([EnumeratorCancellation] CancellationToken token)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, token);
                yield break;
            }
            finally
            {
                exited = true;
            }
        }

        await using (IAsyncEnumerator<AgentStreamEvent> events = TurnEventMerge
            .MergeAsync(Driver, channel.Reader).GetAsyncEnumerator())
        {
            Assert.True(await events.MoveNextAsync());
            Assert.Same(approval, events.Current);
        }
        Assert.True(exited);
    }

    [Fact]
    public async Task ClosedChannel_DoesNotBlockPendingDriver()
    {
        Channel<AgentStreamEvent> channel = Channel.CreateUnbounded<AgentStreamEvent>();
        channel.Writer.Complete();
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<AgentStreamEvent> Driver([EnumeratorCancellation] CancellationToken token)
        {
            await ready.Task.WaitAsync(token);
            yield return new AgentStreamEvent { Type = AgentStreamEventType.Content, Content = "answer" };
        }

        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        await using IAsyncEnumerator<AgentStreamEvent> events = TurnEventMerge
            .MergeAsync(Driver, channel.Reader, timeout.Token).GetAsyncEnumerator();
        Task<bool> move = events.MoveNextAsync().AsTask();
        ready.SetResult();
        Assert.True(await move);
        Assert.Equal("answer", events.Current.Content);
        Assert.False(await events.MoveNextAsync());
    }

    [Fact]
    public async Task BothSourcesReady_PreservesDriverPriorityAndDrainsBufferedEvents()
    {
        Channel<AgentStreamEvent> channel = Channel.CreateUnbounded<AgentStreamEvent>();
        channel.Writer.TryWrite(new AgentStreamEvent { Type = AgentStreamEventType.ApprovalRequested });

        static async IAsyncEnumerable<AgentStreamEvent> Driver([EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            yield return new AgentStreamEvent { Type = AgentStreamEventType.Content };
        }

        List<AgentStreamEventType> types = [];
        await foreach (AgentStreamEvent item in TurnEventMerge.MergeAsync(Driver, channel.Reader))
        {
            types.Add(item.Type);
        }
        Assert.Equal([AgentStreamEventType.Content, AgentStreamEventType.ApprovalRequested], types);
    }
}
