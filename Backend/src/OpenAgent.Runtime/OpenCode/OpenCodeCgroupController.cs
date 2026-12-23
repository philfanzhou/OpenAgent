using System.Globalization;
using Microsoft.Extensions.Logging;

namespace OpenAgent.Runtime.OpenCode;

/// <summary>cgroup 文件系统抽象：真实实现走 System.IO，测试用内存假文件系统注入。</summary>
internal interface IOpenCodeCgroupFs
{
    bool DirectoryExists(string path);
    bool TryCreateDirectory(string path);
    string[] GetDescendants(string path);
    string? TryRead(string path);
    bool TryWrite(string path, string content);
    bool TryDeleteDirectory(string path);
}

internal sealed class OpenCodeCgroupFs : IOpenCodeCgroupFs
{
    public bool DirectoryExists(string path)
    {
        try { return Directory.Exists(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    public bool TryCreateDirectory(string path)
    {
        try { Directory.CreateDirectory(path); return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    public string[] GetDescendants(string path)
    {
        try
        {
            return Directory.GetDirectories(path, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
    }

    public string? TryRead(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    public bool TryWrite(string path, string content)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                File.WriteAllText(path, content);
                return true;
            }
            // cgroup 控制文件写入偶发 EAGAIN；小退避后重试一次，其余错误直接失败。
            catch (IOException) when (attempt == 0)
            {
                System.Threading.Thread.Sleep(50);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return false;
            }
        }
        return false;
    }

    public bool TryDeleteDirectory(string path)
    {
        try { Directory.Delete(path); return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }
}

/// <summary>
/// 单执行进程树的 cgroup v2 资源约束（#349）：创建委托根下的子组，迁入 ACP 主 PID（整个
/// 子进程树随内核自动归组），写入 cpu.max 限速与 memory.max 限额；周期读取 memory.events，
/// 发现 oom_kill 增量即终止整棵进程树并记录终止原因，供错误分类归因到该轮。
/// 创建/写失败（未委托、只读挂载、非 Linux）一律降级关闭并告警，不影响既有执行路径。
/// </summary>
internal sealed class OpenCodeCgroupController : IDisposable
{
    internal const string CgroupMount = "/sys/fs/cgroup";
    private const string SelfCgroupFile = "/proc/self/cgroup";
    private static readonly TimeSpan MonitorInterval = TimeSpan.FromSeconds(1);

    private readonly IOpenCodeCgroupFs _fs;
    private readonly Action? _kill;
    private readonly ILogger _logger;
    private readonly string _directory;
    private readonly long _baselineOomKills;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _monitor;
    private bool _oomKilled;

    internal string Directory => _directory;

    /// <summary>该进程组是否已因内存上限被 OOM 终止（错误分类前置检查）。</summary>
    internal bool OomKilled => Volatile.Read(ref _oomKilled) || HasNewOomKill();

    private bool HasNewOomKill() =>
        ParseOomKills(_fs.TryRead(Path.Combine(_directory, "memory.events"))) > _baselineOomKills;

    private OpenCodeCgroupController(
        IOpenCodeCgroupFs fs, Action? kill, ILogger logger, string directory, long baselineOomKills)
    {
        _fs = fs;
        _kill = kill;
        _logger = logger;
        _directory = directory;
        _baselineOomKills = baselineOomKills;
        _monitor = Task.Run(MonitorAsync);
    }

    /// <summary>
    /// 尝试为进程树附加资源约束：限额未配置或 cgroup 不可写时返回 null（降级关闭）。
    /// kill 在 OOM 终止时被调用（通常为 <c>AcpProcess.Kill</c>）。
    /// </summary>
    internal static OpenCodeCgroupController? TryCreate(
        OpenCodeOptions options, int pid, Action? kill, ILogger logger, IOpenCodeCgroupFs? fs = null)
    {
        bool cpuConfigured = options.CpuQuotaCores > 0;
        bool memoryConfigured = options.MemoryLimitMegabytes > 0;
        if (!cpuConfigured && !memoryConfigured)
        {
            return null;
        }
        IOpenCodeCgroupFs fileSystem = fs ?? new OpenCodeCgroupFs();
        // 真实文件系统路径仅 Linux 存在；注入假文件系统的测试允许跨平台。
        if (fs is null && !OperatingSystem.IsLinux())
        {
            return null;
        }

        string? root = ResolveRoot(options, fileSystem);
        if (root is null || !fileSystem.DirectoryExists(root))
        {
            OpenCodeLog.CgroupUnavailable(logger, options.CgroupRoot ?? CgroupMount, "RootMissing");
            return null;
        }
        string directory = Path.Combine(root, "openagent-" + pid.ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8]);
        if (!fileSystem.TryCreateDirectory(directory))
        {
            OpenCodeLog.CgroupUnavailable(logger, root, "CreateDirectoryDenied");
            return null;
        }
        // 先设限再迁入进程（内核要求；迁移后子进程自动归组）。
        if (cpuConfigured && !fileSystem.TryWrite(Path.Combine(directory, "cpu.max"), CpuMax(options.CpuQuotaCores)))
        {
            fileSystem.TryDeleteDirectory(directory);
            OpenCodeLog.CgroupUnavailable(logger, root, "CpuMaxDenied");
            return null;
        }
        if (memoryConfigured
            && !fileSystem.TryWrite(Path.Combine(directory, "memory.max"),
                (options.MemoryLimitMegabytes * 1024L * 1024L).ToString(CultureInfo.InvariantCulture)))
        {
            fileSystem.TryDeleteDirectory(directory);
            OpenCodeLog.CgroupUnavailable(logger, root, "MemoryMaxDenied");
            return null;
        }
        long baseline = ParseOomKills(fileSystem.TryRead(Path.Combine(directory, "memory.events")));
        if (!fileSystem.TryWrite(Path.Combine(directory, "cgroup.procs"), pid.ToString(CultureInfo.InvariantCulture)))
        {
            fileSystem.TryDeleteDirectory(directory);
            OpenCodeLog.CgroupUnavailable(logger, root, "AttachDenied");
            return null;
        }
        logger.LogInformation(
            "OpenCode cgroup limits attached. Directory={Directory}, CpuQuotaCores={CpuQuotaCores}, MemoryLimitMegabytes={MemoryLimitMegabytes}",
            directory, cpuConfigured ? options.CpuQuotaCores : null, memoryConfigured ? options.MemoryLimitMegabytes : null);
        return new OpenCodeCgroupController(fileSystem, kill, logger, directory, baseline);
    }

    /// <summary>定位委托根：显式配置优先，否则沿 /proc/self/cgroup 的统一层级路径定位自身 cgroup。</summary>
    private static string? ResolveRoot(OpenCodeOptions options, IOpenCodeCgroupFs fs)
    {
        if (!string.IsNullOrWhiteSpace(options.CgroupRoot))
        {
            // 不做 GetFullPath：委托根总是 Unix 形态绝对路径（启动校验已确认绝对），
            // 规范化成 Windows 盘符形态会破坏与假文件系统测试路径键的匹配。
            return options.CgroupRoot.Trim();
        }
        string? unified = fs.TryRead(SelfCgroupFile)?.Split('\n')
            .FirstOrDefault(line => line.StartsWith("0::/", StringComparison.Ordinal));
        if (unified is null)
        {
            return null;
        }
        // 统一层级路径以 / 开头；剥掉前导 / 并用 '/' 拼接，保持 Unix 形态路径
        // （注入假文件系统的测试在非 Linux 平台提供同样的路径键）。
        string relative = unified[4..].Trim().TrimStart('/');
        return CgroupMount + "/" + relative;
    }

    internal static string CpuMax(double cores)
    {
        // 100ms 周期是通用默认值；配额向下取整到微秒，最小 1ms 防止被内核拒绝。
        long quota = Math.Max(1000, (long)Math.Round(cores * 100000, MidpointRounding.AwayFromZero));
        return quota.ToString(CultureInfo.InvariantCulture) + " 100000";
    }

    internal static long ParseOomKills(string? events) => ReadCounter(events, "oom_kill") ?? 0;

    private static long? ReadCounter(string? events, string key)
    {
        if (events is null)
        {
            return null;
        }
        foreach (string line in events.Split('\n'))
        {
            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[0] == key
                && long.TryParse(parts[1], CultureInfo.InvariantCulture, out long value))
            {
                return value;
            }
        }
        return null;
    }

    private async Task MonitorAsync()
    {
        using PeriodicTimer timer = new(MonitorInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(_stopping.Token).ConfigureAwait(false))
            {
                SweepOnce();
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
    }

    /// <summary>读一次 memory.events；oom_kill 超过基线即标记并终止整棵进程树。</summary>
    internal void SweepOnce()
    {
        if (Volatile.Read(ref _oomKilled))
        {
            return;
        }
        if (HasNewOomKill())
        {
            Volatile.Write(ref _oomKilled, true);
            OpenCodeLog.CgroupOomTermination(_logger, _directory);
            try
            {
                _kill?.Invoke();
            }
            catch (Exception error) when (error is InvalidOperationException or IOException)
            {
            }
        }
    }

    public void Dispose()
    {
        _stopping.Cancel();
        try
        {
            _monitor.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException) { }
        _stopping.Dispose();
        // populated 覆盖整个子树。读不到时才逐组检查直接成员。
        long? populated = ReadCounter(_fs.TryRead(Path.Combine(_directory, "cgroup.events")), "populated");
        bool hasProcesses = populated == 1 || (populated == null &&
            (HasDirectProcesses(_directory) || _fs.GetDescendants(_directory).Any(HasDirectProcesses)));
        if (hasProcesses && !_fs.TryWrite(Path.Combine(_directory, "cgroup.kill"), "1"))
        {
            OpenCodeLog.CleanupFailure(_logger, "cgroup.kill", "WriteFailed");
        }

        // cgroupfs 只能逐层 rmdir。进程退出是异步的，重试时重新枚举尚未回收的目录。
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0) Thread.Sleep(100);
            foreach (string child in _fs.GetDescendants(_directory).OrderByDescending(path => path.Length))
            {
                _fs.TryDeleteDirectory(child);
            }
            if (_fs.TryDeleteDirectory(_directory))
            {
                return;
            }
        }
        OpenCodeLog.CleanupFailure(_logger, "cgroup", "RemoveFailed");
    }

    private bool HasDirectProcesses(string directory) =>
        !string.IsNullOrWhiteSpace(_fs.TryRead(Path.Combine(directory, "cgroup.procs")));
}
