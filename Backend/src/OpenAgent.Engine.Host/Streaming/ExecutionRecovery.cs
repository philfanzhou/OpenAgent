using OpenAgent.Contracts.Approvals;
using OpenAgent.Contracts.Conversation;

namespace OpenAgent.Engine.Host.Streaming;

internal sealed class ExecutionRecovery(IChatTaskStore tasks, IToolApprovalService approvals,
    ILogger<ExecutionRecovery> logger) : BackgroundService
{
    internal TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(5);

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await SweepAsync(cancellationToken).ConfigureAwait(false);
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            await SweepAsync(stoppingToken).ConfigureAwait(false);
    }

    private Task SweepAsync(CancellationToken ct) => Task.WhenAll(
        RunAsync(tasks.InterruptUnfinishedAsync, ct),
        RunAsync(approvals.SweepInterruptedAsync, ct));

    private async Task RunAsync(Func<CancellationToken, Task> sweep, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try { await sweep(timeout.Token).ConfigureAwait(false); }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Recovery {Sweep} failed ({ErrorType}).", sweep.Method.Name, error.GetType().Name);
        }
    }
}
