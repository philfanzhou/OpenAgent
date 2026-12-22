using System.Diagnostics;
using Microsoft.Extensions.Options;
using OpenAgent.Application.Execution.Admission;
using Xunit;

namespace OpenAgent.Application.Tests.Execution.Admission;

/// <summary>#349：内存压力采样——cgroup 限额优先、/proc/meminfo 兜底、TTL 缓存。</summary>
public sealed class SystemMemoryLoadSourceTests
{
    private sealed class FakeTimeProvider : TimeProvider
    {
        // 起始时间非 0：0 是"尚未采样"的哨兵值。
        private long _timestamp = Stopwatch.Frequency;
        public void Advance(TimeSpan time) => _timestamp += (long)(time.TotalSeconds * Stopwatch.Frequency);
        public override long GetTimestamp() => _timestamp;
    }

    private static Dictionary<string, string?> CgroupFiles(long limit, long usage) => new()
    {
        ["/proc/self/cgroup"] = "0::/engine\n",
        ["/sys/fs/cgroup/engine/memory.max"] = limit.ToString(),
        ["/sys/fs/cgroup/engine/memory.current"] = usage.ToString(),
    };

    private static Dictionary<string, string?> MemInfoFiles(long totalKb, long availableKb) => new()
    {
        ["/proc/self/cgroup"] = "0::/not-joined\n",
        ["/sys/fs/cgroup/not-joined/memory.max"] = "max",
        ["/proc/meminfo"] = $"MemTotal:       {totalKb} kB\nMemAvailable:   {availableKb} kB\n",
    };

    [Theory]
    [InlineData(1000, 950, false)]  // 已用 95%（余 5% < 10% 阈值）→ 高压
    [InlineData(1000, 850, true)]   // 已用 85%（余 15%）→ 正常
    [InlineData(1000, 910, false)]  // 已用 91%（余 9%，恰低于阈值）→ 高压
    public void IsUnderPressure_CgroupLimit_WinsOverMemInfo(long limit, long usage, bool expectedNotPressure)
    {
        Dictionary<string, string?> files = CgroupFiles(limit, usage);
        // meminfo 同时给出健康值：cgroup 可见限额优先（cgroup 行不被 meminfo 覆盖）。
        foreach (KeyValuePair<string, string?> entry in MemInfoFiles(16000000, 8000000))
        {
            if (entry.Key != "/proc/self/cgroup")
            {
                files[entry.Key] = entry.Value;
            }
        }
        SystemMemoryLoadSource source = new(new AdmissionOptions(),
            TimeProvider.System, path => files.TryGetValue(path, out string? value) ? value : null);

        Assert.Equal(!expectedNotPressure, source.IsUnderPressure());
        Assert.Equal(usage >= limit - limit / 5, source.ShouldReclaimIdle());
    }

    [Fact]
    public void ParentPressure_ReclaimsIdleBeforeBlocking()
    {
        var files = CgroupFiles(1000, 100);
        files["/sys/fs/cgroup/memory.max"] = "2000";
        files["/sys/fs/cgroup/memory.current"] = "1600";
        var source = new SystemMemoryLoadSource(new AdmissionOptions(), TimeProvider.System, path => files.GetValueOrDefault(path));
        Assert.True(source.ShouldReclaimIdle());
        Assert.False(source.IsUnderPressure());
    }

    [Theory]
    [InlineData(1000, 0, true, true)]
    [InlineData(1000, 99, true, true)]
    [InlineData(1000, 100, false, true)]
    [InlineData(1000, 200, false, true)]
    [InlineData(1000, 201, false, false)]
    [InlineData(1000, -1, false, false)]
    [InlineData(0, 0, false, false)]
    public void IsUnderPressure_NoCgroupLimit_FallsBackToMemInfo(
        long totalKb, long availableKb, bool block, bool reclaim)
    {
        Dictionary<string, string?> files = MemInfoFiles(totalKb, availableKb);
        SystemMemoryLoadSource source = new(new AdmissionOptions(),
            TimeProvider.System, path => files.TryGetValue(path, out string? value) ? value : null);

        Assert.Equal(block, source.IsUnderPressure());
        Assert.Equal(reclaim, source.ShouldReclaimIdle());
    }

    [Fact]
    public void IsUnderPressure_UnreadableSources_ReportsNoPressure()
    {
        // 探测失败按无压力处理：过载保护不能反成故障源。
        SystemMemoryLoadSource source = new(new AdmissionOptions(), TimeProvider.System, _ => null);

        Assert.False(source.IsUnderPressure());
        Assert.False(source.ShouldReclaimIdle());
    }

    [Fact]
    public void IsUnderPressure_CachesSampleWithinTtl()
    {
        Dictionary<string, string?> files = CgroupFiles(1000, 950);
        FakeTimeProvider time = new();
        SystemMemoryLoadSource source = new(new AdmissionOptions { MemoryPressureSamplingSeconds = 2 },
            time, path => files.TryGetValue(path, out string? value) ? value : null);

        Assert.True(source.IsUnderPressure());
        files["/sys/fs/cgroup/engine/memory.current"] = "0";
        Assert.True(source.IsUnderPressure());   // TTL 内复用缓存
        time.Advance(TimeSpan.FromSeconds(2.5));
        Assert.False(source.IsUnderPressure());  // 过期后重新采样
    }

    [Theory]
    [InlineData(1000, 100, 10, false)]  // 可用恰为阈值 10%：不低于阈值 → 不算高压
    [InlineData(1000, 90, 10, true)]    // 可用 9% < 10% → 高压
    [InlineData(1000, 100, 5, false)]   // 阈值 5%：可用 10% 不算高压
    [InlineData(1000, 0, 10, true)]     // 无可用 → 高压
    public void PureEvaluator_HeadroomThreshold(long total, long available, int headroomPercent, bool expected)
    {
        Assert.Equal(expected, SystemMemoryLoadSource.IsUnderPressure(total, available, headroomPercent));
    }
}
