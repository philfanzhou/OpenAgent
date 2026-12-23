using System.Diagnostics.Metrics;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Engine.Registry;
using Xunit;

namespace OpenAgent.Engine.Tests.Registry;

public sealed class LoadCollectorTests
{
    private sealed class FixedLoadSource(int active, int queued, int capacity) : IRuntimeLoadSource
    {
        public int ActiveTurns => active;
        public int QueuedTurns => queued;
        public int TurnCapacity => capacity;
        public int KeptProcesses => 0;
    }

    private sealed class Platform(int active, int queued, int capacity, bool pressure = false) : ITurnAdmissionLoadSource
    {
        public TurnAdmissionLoad GetLoad() => new(active, queued, capacity, pressure);
    }

    [Theory]
    [InlineData(0, 3, 1, 50)] // Pi 及等待队列，无 OpenCode 占用。
    [InlineData(2, 4, 2, 75)] // 混合运行时不重复累计。
    [InlineData(4, 4, 0, 100)] // 驱动名额先满。
    [InlineData(0, 8, 9, 100)]
    public void GetTurnSaturation_UsesBusierOfAdmissionAndDriver(int openCode, int active, int queued, int expected)
    {
        LoadCollector collector = new([new FixedLoadSource(openCode, 0, 4)], admissionLoad: new Platform(active, queued, 8));
        Assert.Equal(expected, collector.GetTurnSaturation());
    }

    [Theory]
    [InlineData(0, 0, 8, 0)]
    [InlineData(3, 0, 8, 37)]
    [InlineData(2, 6, 8, 100)]
    [InlineData(8, 20, 8, 100)]
    public void GetTurnSaturation_DemandOverCapacity(int active, int queued, int capacity, int expected)
    {
        Assert.Equal(expected, new LoadCollector([new FixedLoadSource(active, queued, capacity)]).GetTurnSaturation());
    }

    [Fact]
    public void GetTurnSaturation_SeveralSources_SumsDemandAndCapacity()
    {
        LoadCollector collector = new([new FixedLoadSource(1, 0, 4), new FixedLoadSource(1, 2, 4)]);

        Assert.Equal(50, collector.GetTurnSaturation());
    }

    [Fact]
    public void GetTurnSaturation_NoRuntime_ReportsZero()
    {
        Assert.Equal(0, new LoadCollector().GetTurnSaturation());
        Assert.Equal(0, new LoadCollector([]).GetTurnSaturation());
    }

    [Fact]
    public void GetCurrentLoad_SaturatedRuntime_RaisesTheReportedLoad()
    {
        Assert.Equal(100, new LoadCollector(admissionLoad: new Platform(0, 0, 8, pressure: true)).GetCurrentLoad());
        // 此前 3 个轮次在跑、名额已满时，心跳上报的负载是 1 或 0：宿主压力项几乎为 0，又没有名额信号。
        Assert.Equal(100, new LoadCollector([new FixedLoadSource(8, 0, 8)]).GetCurrentLoad());
        Assert.InRange(new LoadCollector([new FixedLoadSource(3, 0, 8)]).GetCurrentLoad(), 37, 100);
    }

    [Fact]
    public void GetGcPressure_UsesPauseAndElapsedTimeSincePreviousSample()
    {
        SamplingClock clock = new();
        TimeSpan totalPause = TimeSpan.FromMinutes(15);
        LoadCollector collector = new(timeProvider: clock, getTotalGcPauseDuration: () => totalPause);
        clock.Advance(TimeSpan.FromHours(24));

        Assert.Equal(0, collector.GetGcPressure());

        clock.Advance(TimeSpan.FromSeconds(10));
        totalPause += TimeSpan.FromSeconds(2);
        Assert.Equal(20, collector.GetGcPressure());

        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(0, collector.GetGcPressure());

        clock.Advance(TimeSpan.FromSeconds(4));
        totalPause += TimeSpan.FromSeconds(1);
        Assert.Equal(25, collector.GetGcPressure());
    }

    private sealed class SamplingClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        internal void Advance(TimeSpan elapsed) => _timestamp += elapsed.Ticks;
    }
}

public sealed class RuntimeLoadMetricsTests
{
    private sealed class FixedLoadSource(int active, int queued, int kept) : IRuntimeLoadSource
    {
        public int ActiveTurns => active;
        public int QueuedTurns => queued;
        public int TurnCapacity => 8;
        public int KeptProcesses => kept;
    }

    [Fact]
    public void ObservableCounters_ReportTheCurrentRuntimeOccupancy()
    {
        using RuntimeLoadMetrics metrics = new([new FixedLoadSource(3, 2, 5)]);
        Dictionary<string, long> readings = Read(metrics.Meter);

        Assert.Equal(3, readings["openagent_engine_runtime_active_turns"]);
        Assert.Equal(2, readings["openagent_engine_runtime_queued_turns"]);
        Assert.Equal(5, readings["openagent_engine_runtime_kept_processes"]);
    }

    [Fact]
    public void ObservableCounters_NoRuntime_ReportZero()
    {
        using RuntimeLoadMetrics metrics = new([]);
        Dictionary<string, long> readings = Read(metrics.Meter);

        Assert.Equal(0, readings["openagent_engine_runtime_active_turns"]);
        Assert.Equal(0, readings["openagent_engine_runtime_queued_turns"]);
        Assert.Equal(0, readings["openagent_engine_runtime_kept_processes"]);
    }

    /// <summary>只读这个实例的仪表：同一个进程里其它测试宿主可能也建了同名指标。</summary>
    private static Dictionary<string, long> Read(Meter meter)
    {
        using MeterListener listener = new();
        Dictionary<string, long> readings = [];
        listener.InstrumentPublished = (instrument, theListener) =>
        {
            if (ReferenceEquals(instrument.Meter, meter) && instrument.Name.StartsWith("openagent_engine_runtime_", StringComparison.Ordinal))
            {
                theListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, _, _) => readings[instrument.Name] = measurement);
        listener.Start();
        listener.RecordObservableInstruments();
        return readings;
    }
}
