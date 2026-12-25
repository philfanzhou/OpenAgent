using System.Globalization;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Runtime;

namespace OpenAgent.Application.Execution.Admission;

/// <summary>
/// 整机内存压力采样（#349）：优先使用引擎自身所在 cgroup v2 的可见限额（沿父链向上，
/// 与 Runtime 侧回收器同一约定），无限额或读取失败时退回 /proc/meminfo 的可用余量。
/// 非 Linux 一律视为无压力。采样带 TTL 缓存，探测失败按无压力处理（过载保护不能反成故障源）。
/// </summary>
internal sealed class SystemMemoryLoadSource : IMemoryLoadSource
{
    private const string CgroupMount = "/sys/fs/cgroup";
    private const string CgroupFile = "/proc/self/cgroup";
    private const string MemInfoFile = "/proc/meminfo";

    private readonly AdmissionOptions _limits;
    private readonly TimeProvider _time;
    private readonly Func<string, string?>? _tryReadFile;
    private readonly object _gate = new();
    private long _sampledAt;
    private (bool Block, bool Reclaim) _lastPressure;

    public SystemMemoryLoadSource(IOptions<AdmissionOptions> options)
        : this(options.Value, TimeProvider.System, null)
    {
    }

    internal SystemMemoryLoadSource(AdmissionOptions limits, TimeProvider time, Func<string, string?>? tryReadFile)
    {
        _limits = limits;
        _time = time;
        _tryReadFile = tryReadFile;
    }

    public bool IsUnderPressure() => Pressure().Block;
    public bool ShouldReclaimIdle() => Pressure().Reclaim;

    private (bool Block, bool Reclaim) Pressure()
    {
        if (!OperatingSystem.IsLinux() && _tryReadFile is null) return default;
        lock (_gate)
        {
            if (_sampledAt == 0 || _time.GetElapsedTime(_sampledAt) >= TimeSpan.FromSeconds(_limits.MemoryPressureSamplingSeconds))
            {
                _lastPressure = Sample(_tryReadFile ?? TryReadFile);
                _sampledAt = _time.GetTimestamp();
            }
            return _lastPressure;
        }
    }

    private (bool Block, bool Reclaim) Sample(Func<string, string?> read)
    {
        var (limit, usage) = ReadCgroupMemory(read);
        var (available, total) = limit.HasValue ? (limit - usage, limit) : ReadMemInfo(read);
        if (total is not > 0 || available is null) return default;
        bool block = IsUnderPressure(total.Value, available.Value, _limits.MemoryPressureHeadroomPercent);
        return (block, block || available.Value <= total.Value / 5);
    }

    /// <summary>纯判定：可用余量占总量比例低于阈值即高压（限额剩余与整机可用同口径）。</summary>
    internal static bool IsUnderPressure(long total, long available, int headroomPercent)
    {
        if (total <= 0)
        {
            return false;
        }
        return (decimal)available * 100 < (decimal)total * Math.Clamp(headroomPercent, 1, 50);
    }

    private (long? Limit, long? Usage) ReadCgroupMemory(Func<string, string?> read)
    {
        string? unified = read(CgroupFile)?.Split('\n').FirstOrDefault(
            line => line.StartsWith("0::/", StringComparison.Ordinal));
        if (unified is null)
        {
            return (null, null);
        }
        // 纯字符串沿父链向上（不用 DirectoryInfo/Path.Combine：前者会把 Unix 形态路径规范化
        // 成 Windows 盘符形态，后者会插入平台分隔符，都会破坏注入假文件系统的测试键匹配）。
        string path = CgroupMount + "/" + unified[4..].Trim().TrimStart('/');
        (long? Limit, long? Usage) tightest = default;
        while (IsWithinMount(path))
        {
            long? limit = ParseKValue(read(path + "/memory.max"));
            long? usage = ParseKValue(read(path + "/memory.current"));
            if (limit is > 0 && usage is not null)
            {
                if (tightest.Limit is null || (decimal)usage.Value / limit.Value > (decimal)tightest.Usage!.Value / tightest.Limit.Value)
                    tightest = (limit, usage);
            }
            int slash = path.LastIndexOf('/');
            if (slash <= 0)
            {
                break;
            }
            path = path[..slash];
        }
        return tightest;
    }

    private static (long? Available, long? Total) ReadMemInfo(Func<string, string?> read)
    {
        string? content = read(MemInfoFile);
        if (content is null)
        {
            return (null, null);
        }
        long? available = null, total = null;
        foreach (string line in content.Split('\n'))
        {
            if (line.StartsWith("MemTotal:", StringComparison.Ordinal))
            {
                total = ParseMemInfoKb(line);
            }
            else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
            {
                available = ParseMemInfoKb(line);
            }
        }
        // MemAvailable 为 0 是有效的高压样本，缺失或解析失败时才为 null。
        return available is >= 0 && total is > 0 ? (available * 1024, total * 1024) : (null, null);
    }

    private static long? ParseMemInfoKb(string line)
    {
        string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && long.TryParse(parts[1], CultureInfo.InvariantCulture, out long kb) ? kb : null;
    }

    private static long? ParseKValue(string? content) =>
        content is not null && long.TryParse(content.Trim(), CultureInfo.InvariantCulture, out long value) ? value : null;

    private static bool IsWithinMount(string fullPath) =>
        fullPath == CgroupMount || fullPath.StartsWith(CgroupMount + "/", StringComparison.Ordinal);

    private static string? TryReadFile(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
