using System.Runtime.CompilerServices;
using System.Threading.Channels;
using OpenAgent.Contracts.Requests;

namespace OpenAgent.Application.Execution;

/// <summary>
/// 把运行时驱动事件流与平台侧轮次事件通道（审批请求/收敛）合并为一个枚举：
/// 两路独立产生（驱动事件来自 ACP session/update，审批事件来自工具执行侧），
/// 任一就绪即转发；驱动流结束后冲刷通道中已缓冲的事件再结束。
/// </summary>
internal static class TurnEventMerge
{
    internal static async IAsyncEnumerable<AgentStreamEvent> MergeAsync(
        Func<CancellationToken, IAsyncEnumerable<AgentStreamEvent>> run,
        ChannelReader<AgentStreamEvent> secondary,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using IAsyncEnumerator<AgentStreamEvent> primary = run(stop.Token).GetAsyncEnumerator();
        Task<bool>? pendingMove = null;
        Task<bool>? pendingWait = null;
        bool channelOpen = true;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                pendingMove ??= primary.MoveNextAsync().AsTask();
                if (channelOpen)
                {
                    pendingWait ??= secondary.WaitToReadAsync(cancellationToken).AsTask();
                    if (await Task.WhenAny(pendingMove, pendingWait).ConfigureAwait(false) != pendingMove)
                    {
                        channelOpen = await pendingWait.ConfigureAwait(false);
                        pendingWait = null;
                        while (secondary.TryRead(out AgentStreamEvent? buffered))
                        {
                            yield return buffered;
                        }
                        continue;
                    }
                }

                Task<bool> move = pendingMove;
                pendingMove = null;
                if (!await move.ConfigureAwait(false))
                {
                    break;
                }
                yield return primary.Current;
            }
        }
        finally
        {
            if (pendingMove != null)
            {
                // 取消或在审批事件后停止读取时，驱动可能仍在 MoveNextAsync 中。
                // 先等它退出再释放枚举器，保留导致本次退出的原始异常。
                await stop.CancelAsync().ConfigureAwait(false);
                await ((Task)pendingMove).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        // 驱动流结束：只冲刷已缓冲事件；通道未完成也立即返回，
        // 避免等待 scope 释放（发生在本枚举之后）造成死锁。
        while (secondary.TryRead(out AgentStreamEvent? buffered))
        {
            yield return buffered;
        }
    }
}
