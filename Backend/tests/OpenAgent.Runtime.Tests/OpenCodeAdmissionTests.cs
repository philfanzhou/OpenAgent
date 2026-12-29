using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;
using Xunit;

namespace OpenAgent.Runtime.Tests;

[Collection(RealOpenCodeCollection.Name)]
public sealed class OpenCodeAdmissionTests
{
    [OpenCodeFact]
    public async Task RunAsync_PhysicalGateTimeoutOrCancellation_DoesNotCreateAnotherWorkspace()
    {
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using ModelFixture model = await ModelFixture.StartAsync(async (context, _) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, context.RequestAborted);
        });
        await using RuntimeFixture runtime = new(model.Endpoint, settings =>
        {
            settings["OpenCode:MaxConcurrentTurns"] = "1";
            settings["OpenCode:QueueTimeoutSeconds"] = "3";
        });
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(45));
        Task active = runtime.CollectAsync(runtime.Request, cancel.Token);
        Task winner = await Task.WhenAny(started.Task, active).WaitAsync(TimeSpan.FromSeconds(30));
        if (winner != started.Task)
        {
            // 首轮若在到达模型前失败（例如启动异常），直接抛出真实异常而不是等满 30 秒超时。
            await active;
            throw new InvalidOperationException("Active turn completed before reaching the model.");
        }
        RuntimeAdmissionException error = await Assert.ThrowsAsync<RuntimeAdmissionException>(() => runtime.CollectAsync(runtime.Request));
        Assert.Equal(AgentErrorCode.RuntimeQueueTimeout, error.ErrorCode);
        using CancellationTokenSource waiting = new(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runtime.CollectAsync(runtime.Request, waiting.Token));
        Assert.Single(Directory.GetDirectories(runtime.Root, "p-*", SearchOption.AllDirectories));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active.WaitAsync(TimeSpan.FromSeconds(15)));
        runtime.AssertWorkspacesReleased();
    }
}
