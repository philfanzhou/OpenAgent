using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Requests;
using OpenAgent.Engine.Host.Streaming;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public sealed class ChatTaskTrackerTests
{
    private static readonly ChatTaskKey Key = new("tenant", "user", "conversation", "turn");

    [Fact]
    public async Task Start_RetriesWithoutBlockingFirstFrameAndUsesResolvedAgent()
    {
        var store = new Mock<IChatTaskStore>();
        TaskCompletionSource unblock = new(TaskCreationOptions.RunContinuationsAsynchronously);
        store.SetupSequence(s => s.StartAsync(It.Is<ChatTaskStart>(t => t.AgentId == "bound"),
                "running", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException()).Returns(unblock.Task);
        var tracker = new ChatTaskTracker(store.Object, NullLogger<ChatTaskTracker>.Instance);
        await using var stream = tracker.TrackAsync(Key, new AgentRequest { Query = "ok" },
            Events(true), default).GetAsyncEnumerator();
        try
        {
            Assert.True(await stream.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            unblock.TrySetResult();
        }
        Assert.False(await stream.MoveNextAsync());
        store.Verify(s => s.StartAsync(It.Is<ChatTaskStart>(t => t.AgentId == "bound"),
            "running", It.IsAny<CancellationToken>()), Times.Exactly(2));
        store.Verify(s => s.UpdateAsync(Key, "completed", null, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task InvalidQuery_DoesNotMaskValidationOrCreateTask()
    {
        var store = new Mock<IChatTaskStore>();
        var tracker = new ChatTaskTracker(store.Object, NullLogger<ChatTaskTracker>.Instance);
        await using var stream = tracker.TrackAsync(Key, new AgentRequest { Query = null! },
            Events(false), default).GetAsyncEnumerator();
        await Assert.ThrowsAsync<ArgumentException>(() => stream.MoveNextAsync().AsTask());
        store.VerifyNoOtherCalls();
    }

    private static async IAsyncEnumerable<AgentStreamEvent> Events(bool valid)
    {
        await Task.Yield();
        if (!valid) throw new ArgumentException("Query is required.");
        yield return new() { Type = AgentStreamEventType.ExecutionStatus, ResolvedAgentId = "bound" };
    }
}
