using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Contracts.Security;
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
    public async Task Dispose_OnlyNestedGroupHasProcess_KillsItAndRemovesSubtree()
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
            Task exited = sleeper.WaitForExitAsync();
            using (controller)
            {
                string child = Directory.CreateDirectory(Path.Combine(controller.Directory, "tools")).FullName;
                File.WriteAllText(Path.Combine(child, "cgroup.procs"), sleeper.Id.ToString());
                Assert.Empty(File.ReadAllText(Path.Combine(controller.Directory, "cgroup.procs")).Trim());
                Assert.False(sleeper.HasExited);
            }

            await exited.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(Directory.Exists(controller.Directory));
        }
        finally
        {
            if (!sleeper.HasExited) sleeper.Kill();
            await sleeper.WaitForExitAsync();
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

    private sealed class LinuxTheoryAttribute : TheoryAttribute
    {
        public LinuxTheoryAttribute()
        {
            if (!OperatingSystem.IsLinux()) Skip = "Requires the Linux cgroup code path.";
        }
    }

    [LinuxTheory]
    [InlineData("OpenCode", "initialize", true, 1)]
    [InlineData("OpenCode", "initialize", false, 2)]
    [InlineData("OpenCode", "session/new", true, 1)]
    [InlineData("OpenCode", "session/prompt", true, 1)]
    [InlineData("Pi", "initialize", true, 1)]
    [InlineData("Pi", "initialize", false, 1)]
    [InlineData("Pi", "session/prompt", true, 1)]
    public async Task WorkerExit_OnlyRetriesOrdinaryOpenCodeDisconnect(
        string provider, string method, bool oom, int starts)
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string worker = Path.Combine(root, "worker");
            const string initialized = """
                {"protocolVersion":1,"agentInfo":{"name":"test","version":"0.1.8"},"agentCapabilities":{"mcpCapabilities":{"http":true},"sessionCapabilities":{"additionalDirectories":{}}}}
                """;
            // 模拟 cgroup 控制文件，进程和 ACP 握手走实际运行时。
            File.WriteAllText(worker, $$"""
                #!/bin/sh
                set -eu
                respond() {
                    id=$(printf '%s' "$request" | sed -n 's/.*"id":"\([^"]*\)".*/\1/p')
                    printf '{"jsonrpc":"2.0","id":"%s","result":%s}\n' "$id" "$1"
                    read -r request
                }
                read -r request
                for group in "${0%/*}"/openagent-$$-*; do
                    test "$(cat "$group/cgroup.procs")" = "$$"
                    test "$(cat "$group/memory.max")" = 67108864
                    test "$(cat "$group/cpu.max")" = "50000 100000"
                    if [ "{{method}}" != initialize ]; then respond '{{initialized}}'; fi
                    if [ "{{method}}" = session/prompt ]; then respond '{"sessionId":"test"}'; fi
                    case "$request" in *'"method":"{{method}}"'*) echo "$$" >> "$0.starts" ;; esac
                    echo "oom_kill {{(oom ? 1 : 0)}}" > "$group/memory.events"
                done
                {{(method == "session/prompt" ? "exec sleep 30" : "exit 1")}}
                """);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(worker, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenCode:Executable"] = worker, ["OpenCode:CgroupRoot"] = root,
                ["OpenCode:WorkspaceRoot"] = Path.Combine(root, "work"),
                ["OpenCode:SessionStateRoot"] = Path.Combine(root, "sessions"),
                ["OpenCode:MemoryLimitMegabytes"] = "64", ["OpenCode:CpuQuotaCores"] = "0.5",
                ["Pi:Enabled"] = "true", ["Pi:AllowedTenants:0"] = "tenant", ["Pi:Executable"] = worker
            }).Build();
            await using var services = new ServiceCollection().AddOpenCodeRuntime(config).BuildServiceProvider();
            IAgentRuntimeDriver runtime = services.GetServices<IAgentRuntimeDriver>().Single(driver => driver.Provider == provider);
            RuntimeInvocation invocation = new(new AgentRuntimeProfile
            {
                AgentId = "agent", Config = new(),
                Model = new LlmConfig { ModelId = "fixture", Endpoint = "http://127.0.0.1:9/v1", ApiKey = "test" },
                Runtime = new RuntimeProfile { Id = "test", Provider = provider, TurnTimeoutSeconds = 10 }
            }, new TurnContext { TenantId = "tenant", UserId = "user", ConversationId = "sample", TraceId = "trace" },
                "", [new("user", "test")], []);

            AgentException error = await Assert.ThrowsAsync<AgentException>(async () =>
            {
                await foreach (var _ in runtime.RunAsync(invocation)) { }
            });

            Assert.Equal(oom ? AgentErrorCode.RuntimeMemoryLimitExceeded : AgentErrorCode.DependencyUnavailable, error.ErrorCode);
            Assert.Equal(starts, File.ReadAllLines(worker + ".starts").Length);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
