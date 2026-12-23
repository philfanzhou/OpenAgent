using Microsoft.Extensions.Logging.Abstractions;
using OpenAgent.Runtime.OpenCode;
using Xunit;

namespace OpenAgent.Runtime.Tests;

/// <summary>
/// #349：cgroup v2 控制器（内存假文件系统注入）——限额未配置/不可写时降级关闭，
/// 成功路径写 cpu.max + memory.max + cgroup.procs，OOM 增量触发终止并只触发一次。
/// </summary>
public sealed class OpenCodeCgroupControllerTests
{
    private sealed class FakeCgroupFs : IOpenCodeCgroupFs
    {
        internal readonly Dictionary<string, string> Files = new();
        internal readonly HashSet<string> Directories = new();
        internal readonly HashSet<string> DeniedWrites = new(StringComparer.OrdinalIgnoreCase);

        internal FakeCgroupFs(string root, long limit, long usage)
        {
            Directories.Add(root);
            Files["/proc/self/cgroup"] = "0::/engine\n";
            Files[root + "/memory.max"] = limit.ToString();
            Files[root + "/memory.current"] = usage.ToString();
        }

        public bool DirectoryExists(string path) => Directories.Contains(path);
        public bool TryCreateDirectory(string path) => Directories.Add(path);
        public string[] GetDescendants(string path) => Directories
            .Where(dir => dir.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.Ordinal)).ToArray();
        public string? TryRead(string path) => Files.TryGetValue(path, out string? value) ? value : null;
        public bool TryWrite(string path, string content)
        {
            if (DeniedWrites.Contains(path)) return false;
            Files[path] = content;
            if (Path.GetFileName(path) == "cgroup.kill" && content == "1")
            {
                string group = path[..path.LastIndexOf(Path.DirectorySeparatorChar)];
                foreach (string dir in GetDescendants(group).Append(group))
                    Files[Path.Combine(dir, "cgroup.procs")] = "";
            }
            return true;
        }
        public bool TryDeleteDirectory(string path) =>
            GetDescendants(path).Length == 0 && string.IsNullOrWhiteSpace(TryRead(Path.Combine(path, "cgroup.procs")))
            && Directories.Remove(path);
    }

    private static OpenCodeOptions Options(double cpu = 2, int memoryMb = 256, string? root = null) => new()
    {
        CpuQuotaCores = cpu,
        MemoryLimitMegabytes = memoryMb,
        CgroupRoot = root,
    };

    [Fact]
    public void TryCreate_NoLimitsConfigured_ReturnsNull()
    {
        Assert.Null(OpenCodeCgroupController.TryCreate(
            new OpenCodeOptions(), 42, null, NullLogger.Instance, new FakeCgroupFs("/sys/fs/cgroup/engine", 1000, 0)));
    }

    [Fact]
    public void TryCreate_RootMissing_ReturnsNull()
    {
        // 自动定位到的 /sys/fs/cgroup/engine 不存在（未挂载或层级不同）。
        FakeCgroupFs fs = new("/sys/fs/cgroup/other", 1000, 0);
        Assert.Null(OpenCodeCgroupController.TryCreate(
            Options(), 42, null, NullLogger.Instance, fs));
    }

    [Fact]
    public void TryCreate_ExplicitRootMissing_ReturnsNull()
    {
        FakeCgroupFs fs = new("/sys/fs/cgroup/other", 1000, 0);
        Assert.Null(OpenCodeCgroupController.TryCreate(
            Options(root: "/sys/fs/cgroup/engine"), 42, null, NullLogger.Instance, fs));
    }

    [Fact]
    public void TryCreate_WriteDenied_DegradesToNullWithoutThrowing()
    {
        FakeCgroupFs fs = new("/sys/fs/cgroup/engine", 1000, 0);
        // 目录创建被拒绝（未委托的只读挂载）：降级关闭，不抛异常。
        Assert.Null(OpenCodeCgroupController.TryCreate(
            Options(), 42, null, NullLogger.Instance, new DeniedCreateFs(fs)));
    }

    private sealed class DeniedCreateFs(FakeCgroupFs inner) : IOpenCodeCgroupFs
    {
        public bool DirectoryExists(string path) => inner.DirectoryExists(path);
        public bool TryCreateDirectory(string path) => false;
        public string[] GetDescendants(string path) => inner.GetDescendants(path);
        public string? TryRead(string path) => inner.TryRead(path);
        public bool TryWrite(string path, string content) => inner.TryWrite(path, content);
        public bool TryDeleteDirectory(string path) => inner.TryDeleteDirectory(path);
    }

    [Fact]
    public void TryCreate_WritesLimitsAndAttachesProcessTree()
    {
        FakeCgroupFs fs = new("/sys/fs/cgroup/engine", 1000, 0);
        using OpenCodeCgroupController? controller = OpenCodeCgroupController.TryCreate(
            Options(cpu: 2, memoryMb: 256, root: "/sys/fs/cgroup/engine"), 1234, null, NullLogger.Instance, fs);

        Assert.NotNull(controller);
        Assert.True(fs.DirectoryExists(controller!.Directory));
        Assert.Equal("200000 100000", fs.Files[Path.Combine(controller.Directory, "cpu.max")]);
        Assert.Equal((256L * 1024 * 1024).ToString(), fs.Files[Path.Combine(controller.Directory, "memory.max")]);
        Assert.Equal("1234", fs.Files[Path.Combine(controller.Directory, "cgroup.procs")]);
    }

    [Fact]
    public void Dispose_RemovesTheSubgroup()
    {
        FakeCgroupFs fs = new("/sys/fs/cgroup/engine", 1000, 0);
        OpenCodeCgroupController? controller = OpenCodeCgroupController.TryCreate(
            Options(root: "/sys/fs/cgroup/engine"), 1234, null, NullLogger.Instance, fs);
        Assert.NotNull(controller);

        controller!.Dispose();

        Assert.Equal("1", fs.Files[Path.Combine(controller.Directory, "cgroup.kill")]);
        Assert.False(fs.DirectoryExists(controller.Directory));
    }

    [Fact]
    public void TryWrite_RepeatedIOException_ReturnsFalse()
    {
        string missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "cgroup.kill");
        Assert.False(new OpenCodeCgroupFs().TryWrite(missing, "1"));
    }

    [Theory]
    [InlineData("frozen 0\npopulated 1\n", true)]
    [InlineData("populated 0\nfrozen 0\n", false)]
    [InlineData(null, true)]
    public void Dispose_NestedGroups_ReapsOnlyTheOwnedSubtree(string? events, bool populated)
    {
        const string root = "/sys/fs/cgroup/engine";
        FakeCgroupFs fs = new(root, 1000, 0);
        var controller = OpenCodeCgroupController.TryCreate(Options(root: root), 1234, null, NullLogger.Instance, fs)!;
        string group = controller.Directory;
        string child = Path.Combine(group, "tools");
        string leaf = Path.Combine(child, ".worker");
        string sibling = group + "-other";
        fs.Directories.UnionWith([child, leaf, sibling]);
        fs.Files[Path.Combine(group, "cgroup.procs")] = "";
        if (events != null) fs.Files[Path.Combine(group, "cgroup.events")] = events;
        fs.Files[Path.Combine(leaf, "cgroup.procs")] = populated ? "5678\n" : "";
        fs.Files[Path.Combine(sibling, "cgroup.procs")] = "9000\n";

        controller.Dispose();

        Assert.Equal(populated ? "1" : null, fs.TryRead(Path.Combine(group, "cgroup.kill")));
        Assert.False(fs.DirectoryExists(leaf));
        Assert.False(fs.DirectoryExists(child));
        Assert.False(fs.DirectoryExists(group));
        Assert.True(fs.DirectoryExists(root));
        Assert.True(fs.DirectoryExists(sibling));
        Assert.Equal("9000\n", fs.TryRead(Path.Combine(sibling, "cgroup.procs")));
    }

    [Fact]
    public void Dispose_KillDenied_LeavesLiveGroupIntact()
    {
        const string root = "/sys/fs/cgroup/engine";
        FakeCgroupFs fs = new(root, 1000, 0);
        var controller = OpenCodeCgroupController.TryCreate(Options(root: root), 1234, null, NullLogger.Instance, fs)!;
        fs.DeniedWrites.Add(Path.Combine(controller.Directory, "cgroup.kill"));

        controller.Dispose();

        Assert.True(fs.DirectoryExists(controller.Directory));
        Assert.Equal("1234", fs.TryRead(Path.Combine(controller.Directory, "cgroup.procs")));
    }

    [Fact]
    public void SweepOnce_OomKillIncrement_KillsOnceAndStops()
    {
        FakeCgroupFs fs = new("/sys/fs/cgroup/engine", 1000, 0);
        int kills = 0;
        using OpenCodeCgroupController? controller = OpenCodeCgroupController.TryCreate(
            Options(root: "/sys/fs/cgroup/engine"), 1234, () => kills++, NullLogger.Instance, fs);
        Assert.NotNull(controller);

        fs.Files[Path.Combine(controller!.Directory, "memory.events")] = "low 0\noom 1\noom_kill 1\n";
        Assert.True(controller.OomKilled);
        controller.SweepOnce();

        Assert.True(controller.OomKilled);
        Assert.Equal(1, kills);

        // 已终止后不再重复 kill。
        controller.SweepOnce();
        Assert.Equal(1, kills);
    }

    [Fact]
    public void SweepOnce_NoOomKillOrBaselineOnly_DoesNothing()
    {
        FakeCgroupFs fs = new("/sys/fs/cgroup/engine", 1000, 0);
        int kills = 0;
        using OpenCodeCgroupController? controller = OpenCodeCgroupController.TryCreate(
            Options(root: "/sys/fs/cgroup/engine"), 1234, () => kills++, NullLogger.Instance, fs);
        Assert.NotNull(controller);

        // 无 events 文件（读取失败）与空事件都不触发。
        controller!.SweepOnce();
        fs.Files[Path.Combine(controller.Directory, "memory.events")] = "oom 5\noom_kill 0\n";
        controller.SweepOnce();

        Assert.False(controller.OomKilled);
        Assert.Equal(0, kills);
    }

    [Theory]
    [InlineData(2.0, "200000 100000")]
    [InlineData(0.5, "50000 100000")]
    [InlineData(0.01, "1000 100000")]   // 最小 1ms 配额，防止被内核拒绝
    public void CpuMax_FormatsQuotaPeriod(double cores, string expected)
    {
        Assert.Equal(expected, OpenCodeCgroupController.CpuMax(cores));
    }

    [Theory]
    [InlineData("low 0\noom 2\noom_kill 3\n", 3)]
    [InlineData("oom_kill 12\n", 12)]
    [InlineData("", 0)]
    [InlineData("oom 1\n", 0)]
    public void ParseOomKills_ReadsCounter(string events, long expected)
    {
        Assert.Equal(expected, OpenCodeCgroupController.ParseOomKills(events));
        Assert.Equal(0, OpenCodeCgroupController.ParseOomKills(null));
    }
}
