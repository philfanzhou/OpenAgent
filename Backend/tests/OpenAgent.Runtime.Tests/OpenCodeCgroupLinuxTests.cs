using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using OpenAgent.Runtime.OpenCode;
using Xunit;

namespace OpenAgent.Runtime.Tests;

/// <summary>
/// #349：真实 cgroup v2 交互（需要委托给测试用户；Docker 用
/// <c>--target runtime-cgroup-tests</c>）。对 sleep 进程建组、限速、迁入并回收。
/// </summary>
public sealed class OpenCodeCgroupLinuxTests
{
    [OpenCodeCgroupFact(requireKill: true)]
    public void Dispose_OnlyNestedGroupHasProcess_KillsItAndRemovesSubtree()
    {
        string unified = File.ReadLines("/proc/self/cgroup")
            .First(line => line.StartsWith("0::/", StringComparison.Ordinal));
        string root = OpenCodeCgroupFactAttribute.ResolveTestRoot(unified);
        using Process sleeper = Process.Start("sleep", "60")
            ?? throw new InvalidOperationException("sleep is required for the cgroup probe.");
        try
        {
            var options = new OpenCodeOptions { CpuQuotaCores = 1, CgroupRoot = root };
            var controller = OpenCodeCgroupController.TryCreate(options, sleeper.Id, null, NullLogger.Instance);
            Assert.NotNull(controller);
            using (controller)
            {
                string child = Directory.CreateDirectory(Path.Combine(controller.Directory, "tools")).FullName;
                File.WriteAllText(Path.Combine(child, "cgroup.procs"), sleeper.Id.ToString());
                Assert.Empty(File.ReadAllText(Path.Combine(controller.Directory, "cgroup.procs")).Trim());
                Assert.False(sleeper.HasExited);
            }

            Assert.True(sleeper.WaitForExit(5000));
            Assert.False(Directory.Exists(controller.Directory));
        }
        finally
        {
            if (!sleeper.HasExited) sleeper.Kill();
        }
    }

    [OpenCodeCgroupFact]
    public void RealCgroup_AttachesLimitsAndRecyclesAfterProcessExit()
    {
        string? unified = File.ReadLines("/proc/self/cgroup")
            .FirstOrDefault(line => line.StartsWith("0::/", StringComparison.Ordinal));
        Assert.NotNull(unified);
        string root = OpenCodeCgroupFactAttribute.ResolveTestRoot(unified!);

        using Process sleeper = Process.Start("sleep", "60")
            ?? throw new InvalidOperationException("sleep is required for the cgroup probe.");
        OpenCodeCgroupController? controller = null;
        try
        {
            controller = OpenCodeCgroupController.TryCreate(new OpenCodeOptions
            {
                CpuQuotaCores = 1,
                MemoryLimitMegabytes = 512,
                CgroupRoot = root,
            }, sleeper.Id, null, NullLogger.Instance);

            Assert.NotNull(controller);
            Assert.True(File.Exists(Path.Combine(controller!.Directory, "cpu.max")));
            Assert.Equal("100000 100000", File.ReadAllText(Path.Combine(controller.Directory, "cpu.max")).Trim());
            Assert.True(File.Exists(Path.Combine(controller.Directory, "memory.max")));
            Assert.Equal((512L * 1024 * 1024).ToString(),
                File.ReadAllText(Path.Combine(controller.Directory, "memory.max")).Trim());
            Assert.Equal(sleeper.Id.ToString(),
                File.ReadAllText(Path.Combine(controller.Directory, "cgroup.procs")).Trim());

            controller.SweepOnce();
            Assert.False(controller.OomKilled);
        }
        finally
        {
            if (!sleeper.HasExited)
            {
                sleeper.Kill(entireProcessTree: true);
            }
            sleeper.WaitForExit(5000);
            controller?.Dispose();
        }
        // 组内进程退出后子组可移除（进程仍在组内时 rmdir 会因 EBUSY 失败）。
        Assert.NotNull(controller);
        Assert.False(Directory.Exists(controller.Directory));
    }
}
