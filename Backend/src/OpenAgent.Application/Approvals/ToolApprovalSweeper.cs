using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenAgent.Contracts.Approvals;

namespace OpenAgent.Application.Approvals;

/// <summary>
/// 启动恢复：重启后进程内审批等待已丢失，把残留的 Pending 记录统一标为
/// Timeout（只改状态不执行）。新一轮工具调用会重新请求审批。
/// </summary>
internal sealed class ToolApprovalSweeper(IToolApprovalService approvals, ILogger<ToolApprovalSweeper>? logger = null)
    : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        int swept = await approvals.SweepInterruptedAsync(cancellationToken).ConfigureAwait(false);
        if (swept > 0 && logger is not null)
        {
            ApprovalLog.InterruptedApprovalsSwept(logger, swept);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>审批域源生成日志。</summary>
internal static partial class ApprovalLog
{
    [LoggerMessage(EventId = 2310, Level = LogLevel.Warning,
        Message = "Marked {Count} interrupted tool approvals as timeout on startup")]
    internal static partial void InterruptedApprovalsSwept(ILogger logger, int count);
}
