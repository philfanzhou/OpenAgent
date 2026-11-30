using System.Diagnostics.Metrics;
using Microsoft.Extensions.Hosting;
using OpenAgent.Contracts.Runtime;

namespace OpenAgent.Engine.Registry;

/// <summary>
/// 随宿主启动，采集已注册运行时负载来源的当前占用。当前来源为 OpenCode，空集合上报 0。
/// </summary>
internal sealed class RuntimeLoadMetrics : IHostedService, IDisposable
{
    // 与 EngineMeter 同名：宿主的指标导出只订阅这一个 Meter 名。
    private readonly Meter _meter = new("OpenAgent.Engine");
    private readonly IReadOnlyList<IRuntimeLoadSource> _sources;

    public RuntimeLoadMetrics(IEnumerable<IRuntimeLoadSource> sources)
    {
        _sources = sources.ToArray();
        _meter.CreateObservableUpDownCounter(
            "openagent_engine_runtime_active_turns",
            () => Sum(source => source.ActiveTurns),
            description: "Executing turns reported by runtime load sources (currently OpenCode).");
        _meter.CreateObservableUpDownCounter(
            "openagent_engine_runtime_queued_turns",
            () => Sum(source => source.QueuedTurns),
            description: "Queued turns reported by runtime load sources (currently OpenCode).");
        _meter.CreateObservableUpDownCounter(
            "openagent_engine_runtime_kept_processes",
            () => Sum(source => source.KeptProcesses),
            description: "Idle processes kept alive for reuse, reported by runtime load sources (currently OpenCode).");
    }

    internal Meter Meter => _meter;

    private long Sum(Func<IRuntimeLoadSource, int> measure) => _sources.Sum(measure);

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose() => _meter.Dispose();
}
