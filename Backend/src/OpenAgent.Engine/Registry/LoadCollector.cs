using OpenAgent.Contracts.Runtime;

namespace OpenAgent.Engine.Registry;

/// <summary>
/// 随心跳上报 Engine 负载（0–100），取平台准入、运行时名额饱和度与 Engine 进程压力的最大值。
/// </summary>
internal sealed class LoadCollector(
    IReadOnlyList<IRuntimeLoadSource>? runtimeLoad = null,
    TimeProvider? timeProvider = null,
    Func<TimeSpan>? getTotalGcPauseDuration = null,
    ITurnAdmissionLoadSource? admissionLoad = null)
{
    private readonly IReadOnlyList<IRuntimeLoadSource> _runtimeLoad = runtimeLoad ?? [];
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly Func<TimeSpan> _getTotalGcPauseDuration = getTotalGcPauseDuration ?? GC.GetTotalPauseDuration;
    private readonly object _gcSampleLock = new();
    private (long Timestamp, TimeSpan TotalPause)? _lastGcSample;

    internal int GetCurrentLoad()
    {
        try
        {
            var hostPressure = (int)(GetMemoryPressure() * 0.4
                + GetGcPressure() * 0.3
                + GetThreadPoolPressure() * 0.3);
            return Math.Clamp(Math.Max(hostPressure, GetTurnSaturation()), 0, 100);
        }
        catch
        {
            return 50;
        }
    }

    /// <summary>运行与排队轮次占名额容量的比例，保留在 0–100 的上报范围内。</summary>
    internal int GetTurnSaturation()
    {
        int capacity = 0;
        int demand = 0;
        foreach (IRuntimeLoadSource source in _runtimeLoad)
        {
            capacity += source.TurnCapacity;
            demand += source.ActiveTurns + source.QueuedTurns;
        }
        // 已进入驱动的轮次同时占用平台名额，两层取较大值。
        TurnAdmissionLoad platform = admissionLoad?.GetLoad() ?? default;
        return platform.UnderPressure ? 100
            : Math.Max(Saturation(demand, capacity), Saturation(platform.Active + platform.Queued, platform.Capacity));

        static int Saturation(int turns, int slots) =>
            slots > 0 ? (int)Math.Clamp((long)turns * 100 / slots, 0, 100) : 0;
    }

    /// <summary>Engine 托管堆占 GC 可用内存的比例。</summary>
    internal int GetMemoryPressure()
    {
        try
        {
            var gcInfo = GC.GetGCMemoryInfo();
            var totalMemory = gcInfo.TotalAvailableMemoryBytes;
            var usedMemory = GC.GetTotalMemory(false);
            return totalMemory > 0
                ? Math.Clamp((int)(usedMemory * 100 / totalMemory), 0, 100)
                : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>两次心跳采样间的 GC 暂停时间占比。第一次采样建立基线。</summary>
    internal int GetGcPressure()
    {
        try
        {
            lock (_gcSampleLock)
            {
                TimeSpan totalPause = _getTotalGcPauseDuration();
                long timestamp = _timeProvider.GetTimestamp();
                if (_lastGcSample is not { } previous)
                {
                    _lastGcSample = (timestamp, totalPause);
                    return 0;
                }

                TimeSpan elapsed = _timeProvider.GetElapsedTime(previous.Timestamp, timestamp);
                if (elapsed <= TimeSpan.Zero) return 0;

                _lastGcSample = (timestamp, totalPause);
                double percentage = 100.0 * (totalPause - previous.TotalPause).Ticks / elapsed.Ticks;
                return (int)Math.Clamp(percentage, 0, 100);
            }
        }
        catch
        {
            return 0;
        }
    }

    internal int GetThreadPoolPressure()
    {
        try
        {
            ThreadPool.GetAvailableThreads(out var workers, out var completionPorts);
            ThreadPool.GetMaxThreads(out var maxWorkers, out var maxCompletionPorts);
            var workerUtilization = maxWorkers > 0 ? (maxWorkers - workers) * 100 / maxWorkers : 0;
            var ioUtilization = maxCompletionPorts > 0 ? (maxCompletionPorts - completionPorts) * 100 / maxCompletionPorts : 0;
            return Math.Clamp(Math.Max(workerUtilization, ioUtilization), 0, 100);
        }
        catch
        {
            return 0;
        }
    }
}
