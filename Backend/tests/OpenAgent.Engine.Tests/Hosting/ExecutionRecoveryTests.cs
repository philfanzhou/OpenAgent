using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OpenAgent.Contracts.Approvals;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Engine.Host.Streaming;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public sealed class ExecutionRecoveryTests
{
    [Fact]
    public async Task Recovery_RetriesWithoutRestartAndKeepsSweepsIndependent()
    {
        var tasks = new Mock<IChatTaskStore>();
        var approvals = new Mock<IToolApprovalService>();
        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        tasks.Setup(t => t.InterruptUnfinishedAsync(It.IsAny<CancellationToken>())).Returns(() =>
        {
            if (++attempts == 1) throw new TimeoutException();
            retried.TrySetResult();
            return Task.CompletedTask;
        });
        using var recovery = new ExecutionRecovery(tasks.Object, approvals.Object, NullLogger<ExecutionRecovery>.Instance)
        {
            Interval = TimeSpan.FromMilliseconds(20)
        };
        await recovery.StartAsync(default);
        await retried.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await recovery.StopAsync(default);
        approvals.Verify(a => a.SweepInterruptedAsync(It.IsAny<CancellationToken>()), Times.AtLeast(2));
    }
}
