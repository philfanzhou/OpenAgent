using System.Threading.Channels;
using OpenAgent.Application.Execution;
using OpenAgent.Contracts.Requests;
using Xunit;

namespace OpenAgent.Application.Tests.Execution;

public sealed class TurnEventMergeTests
{
    [Fact]
    public async Task MergeAsync_CancelledWhilePrimaryMoveNextPending_WaitsForPrimaryBeforeExit()
    {
        // Arrange
        Channel<AgentStreamEvent> platform = Channel.CreateUnbounded<AgentStreamEvent>(
            new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = false });
        using CancellationTokenSource cancellation = new();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using IAsyncEnumerator<AgentStreamEvent> primary = HoldUntilReleasedAsync(release).GetAsyncEnumerator();
        await using IAsyncEnumerator<AgentStreamEvent> events = TurnEventMerge.MergeAsync(
            primary, platform.Reader, cancellation.Token).GetAsyncEnumerator();
        Assert.True(await events.MoveNextAsync());
        ValueTask<bool> pending = events.MoveNextAsync();

        // Act
        cancellation.Cancel();
        // 取消的续体在线程池上执行，给它运行的机会。
        await Task.Delay(TimeSpan.FromMilliseconds(100));

        // Assert：驱动流的 MoveNextAsync 尚未结束时，合并流不能先行退出；
        // 否则调用方随后释放驱动枚举器会抛 NotSupportedException（编译器生成的迭代器语义）。
        Assert.False(pending.IsCompleted);
        release.SetException(new OperationCanceledException(cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.AsTask());
    }

    /// <summary>输出一条事件后停在外部放行之前，模拟驱动的取消续体尚未执行。</summary>
    private static async IAsyncEnumerable<AgentStreamEvent> HoldUntilReleasedAsync(TaskCompletionSource release)
    {
        yield return new AgentStreamEvent { Type = AgentStreamEventType.Content, Content = "partial" };
        await release.Task.ConfigureAwait(false);
    }
}
