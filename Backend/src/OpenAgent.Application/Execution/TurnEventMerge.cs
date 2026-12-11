using System.Runtime.CompilerServices;
using System.Threading.Channels;
using OpenAgent.Contracts.Requests;

namespace OpenAgent.Application.Execution;

/// <summary>
/// 把运行时驱动事件流与平台侧轮次事件通道（审批请求/收敛）合并为一个枚举：
/// 两路独立产生（驱动事件来自 ACP session/update，审批事件来自工具执行侧），
/// 任一就绪即转发；驱动流结束后冲刷通道中已缓冲的事件再结束。
/// 本枚举退出时驱动流的 MoveNextAsync 必然已经结束，调用方可直接释放驱动枚举器。
/// </summary>
internal static class TurnEventMerge
{
    internal static async IAsyncEnumerable<AgentStreamEvent> MergeAsync(
        IAsyncEnumerator<AgentStreamEvent> primary,
        ChannelReader<AgentStreamEvent> secondary,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Task<bool>? pendingMove = null;
        Task<bool>? pendingWait = null;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                pendingMove ??= primary.MoveNextAsync().AsTask();
                pendingWait ??= secondary.WaitToReadAsync(cancellationToken).AsTask();
                Task completed = await Task.WhenAny(pendingMove!, pendingWait!).ConfigureAwait(false);
                if (completed == pendingMove)
                {
                    if (!await pendingMove.ConfigureAwait(false))
                    {
                        break;
                    }
                    yield return primary.Current;
                    pendingMove = null;
                }
                else
                {
                    // 通道在轮次结束（scope 释放）时完成；完成并不代表驱动流结束，
                    // 只是不再等它，继续单独消费驱动流。
                    if (!await pendingWait.ConfigureAwait(false))
                    {
                        pendingWait = null;
                        continue;
                    }
                    while (secondary.TryRead(out AgentStreamEvent? buffered))
                    {
                        yield return buffered!;
                    }
                    pendingWait = null;
                }
            }
            // 驱动流结束：只冲刷已缓冲事件；通道未完成也立即返回，
            // 避免等待 scope 释放（发生在本枚举之后）造成死锁。
            while (secondary.TryRead(out AgentStreamEvent? buffered))
            {
                yield return buffered!;
            }
        }
        finally
        {
            // 通道等待被取消时本枚举先于驱动流退出，primary 的 MoveNextAsync 可能仍在进行。
            // 编译器生成的迭代器此时被 DisposeAsync 会抛 NotSupportedException，并覆盖已确定的
            // 退出原因（超时/取消）；因此退出前先等它结束，结果不再向调用方传播。
            if (pendingMove is not null)
            {
                try
                {
                    await pendingMove.ConfigureAwait(false);
                }
                catch
                {
                    // 驱动以取消或失败收尾属于预期。
                }
            }
        }
    }
}
