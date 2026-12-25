using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Runtime.Acp.Client;
using OpenAgent.Runtime.Acp.Processes;
using OpenAgent.Runtime.Acp.Protocol;

namespace OpenAgent.Runtime.OpenCode;

/// <summary>进程句柄和当前会话的工作区及检查点。</summary>
internal sealed class OpenCodeAgentProcess(
    AcpProcess process, AcpClient client, InitializeResponse initialized, string key, string home,
    OpenCodeSessionState.Snapshot? restored = null, string? sessionHome = null)
{
    internal AcpProcess Process { get; } = process;
    internal AcpClient Client { get; } = client;
    internal InitializeResponse Initialized { get; } = initialized;
    internal string Key { get; } = key;
    internal string Owner { get; } = Path.GetDirectoryName(home)!;
    internal string Home { get; } = home;
    internal string SessionHome { get; } = sessionHome ?? home;
    internal string Workspace { get; } = Path.Combine(sessionHome ?? home, "workspace");
    internal string? SharedKey { get; init; }
    internal ModelModality Modality { get; init; }
    internal DateTimeOffset IdleDeadline;
    internal int Sessions;
    internal string? SessionId = restored?.SessionId;
    internal string? HistoryCheckpoint = restored?.Checkpoint;
    internal int? HistoryRuntimeMajor = restored?.RuntimeMajor;
    internal string? ToolSchema = restored?.ToolSchema;
    internal bool Persisted;
    internal FileStream? OwnerLease { get; init; }
    internal string? Generation { get; init; }
    /// <summary>进程树的 cgroup 资源约束句柄（#349）；未启用或降级关闭时为 null。</summary>
    internal OpenCodeCgroupController? Cgroup { get; set; }
    internal HashSet<string> ReportedCompactions { get; } = (restored?.ReportedCompactions ?? []).ToHashSet(StringComparer.Ordinal);
    internal int? RuntimeMajor { get; } = Version.TryParse(initialized?.AgentInfo?.Version, out Version? version) ? version.Major : null;
    internal bool CanResumeSession => Initialized.AgentCapabilities?.SessionCapabilities is { Resume: not null, Close: not null };
    internal bool IsAlive => !Process.Exit.IsCompleted && !Client.Connection.Completion.IsCompleted;
}

/// <summary>每个会话保留一个空闲进程；池满时回收最久未使用者，工作区随进程回收。</summary>
internal sealed class OpenCodeProcessKeeper : IAsyncDisposable
{
    private readonly IMemoryLoadSource? _memory;
    private readonly OpenCodeOptions _options;
    private readonly ILogger<OpenCodeProcessKeeper> _logger;
    private readonly Dictionary<string, OpenCodeAgentProcess> _kept = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _sweep;
    private readonly object _gate = new();
    private int _reused;
    private bool _disposed;

    internal int KeptCount { get { lock (_gate) { return _kept.Count; } } }
    internal int ReusedCount { get { lock (_gate) { return _reused; } } }

    public OpenCodeProcessKeeper(IOptions<OpenCodeOptions> options, ILogger<OpenCodeProcessKeeper> logger, IMemoryLoadSource? memory = null)
    {
        _options = options.Value;
        _memory = memory;
        _logger = logger;
        _sweep = _options.KeepAliveSeconds > 0 ? Task.Run(SweepAsync) : Task.CompletedTask;
    }

    internal async Task<OpenCodeAgentProcess> AcquireAsync(
        string key, string parent, OpenCodeLaunchSpec launch, RuntimeInvocation invocation, CancellationToken ct, OpenCodeSessionState.Snapshot? restored = null)
    {
        ct.ThrowIfCancellationRequested();
        OpenCodeAgentProcess? cached;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _kept.Remove(parent, out cached);
        }
        if (cached is not null)
        {
            if (cached.Key == key && cached.Modality == invocation.Profile.Model.Modality
                && cached.IsAlive && DateTimeOffset.UtcNow < cached.IdleDeadline && OwnsHome(cached))
            {
                lock (_gate) { _reused++; }
                return cached;
            }
            await DestroyAsync(cached, holdsSessionLease: true).ConfigureAwait(false);
        }

        string home = Path.Combine(parent, restored?.Home ?? "p-" + Guid.NewGuid().ToString("N"));
        string generation = Guid.NewGuid().ToString("N");
        OpenCodeCgroupController? group = null;
        AcpProcess? process = null;
        AcpClient? client = null;
        try
        {
            OpenCodeWorkspace.RemoveUnusedHomes(parent, home, _logger);
            string workspace = Path.Combine(home, "workspace");
            OpenCodeWorkspace.CreatePrivateDirectory(home);
            OpenCodeWorkspace.CreatePrivateDirectory(workspace);
            // 工作区持有独立副本：平台的 Skill 缓存租约在轮次结束后即可释放。
            OpenCodeSkills.Materialize(workspace, invocation.Skills, ct);
            AcpProcessOptions start = OpenCodeProcess.Create(launch, invocation, _options.AllowedNativeTools, home);
            // Another Engine may restore the same home while this process is idle.
            FileInfo ownership = new(Path.Combine(home, OpenCodeWorkspace.ProcessOwnershipFile));
            if (ownership.Exists || ownership.LinkTarget is not null) OpenCodeWorkspace.RejectLink(ownership);
            File.WriteAllText(ownership.FullName, generation);
            (process, client, InitializeResponse initialized, group) = await OpenCodeProcess.StartAsync(start, new()
            {
                RequestTimeout = TimeSpan.FromSeconds(_options.RequestTimeoutSeconds)
            }, _options, _logger, ct).ConfigureAwait(false);
            return new OpenCodeAgentProcess(process, client, initialized, key, home, restored)
            {
                Modality = invocation.Profile.Model.Modality,
                OwnerLease = OpenCodeOwnerLease.Pin(parent),
                Generation = generation,
                Cgroup = group
            };
        }
        catch
        {
            // 恢复路径的 home 承载已提交的原生会话状态：启动失败时保留，防止误删检查点。
            await DestroyAsync(client, process, home, restored is not null, cgroup: group).ConfigureAwait(false);
            throw;
        }
    }

    internal async Task RetireOwnerAsync(string owner)
    {
        OpenCodeAgentProcess? process;
        lock (_gate)
        {
            _kept.Remove(owner, out process);
        }
        if (process is not null) await DestroyAsync(process, holdsSessionLease: true).ConfigureAwait(false);
    }

    internal async ValueTask ReleaseAsync(OpenCodeAgentProcess process, bool healthy)
    {
        OpenCodeAgentProcess? retired = process;
        lock (_gate)
        {
            if (!_disposed && healthy && process.IsAlive && _options.KeepAliveSeconds > 0
                && process.Sessions < _options.MaxSessionsPerProcess)
            {
                _kept.Remove(process.Owner, out retired);
                if (retired is null && _kept.Count >= _options.MaxKeptProcesses)
                {
                    // TTL 相同，最早到期者就是最久未使用者；只淘汰空闲项。
                    retired = _kept.Values.MinBy(entry => entry.IdleDeadline)!;
                    _kept.Remove(retired.Owner);
                }
                process.IdleDeadline = DateTimeOffset.UtcNow.AddSeconds(_options.KeepAliveSeconds);
                _kept[process.Owner] = process;
            }
        }
        if (retired is not null)
        {
            await DestroyAsync(retired, holdsSessionLease: ReferenceEquals(retired, process)).ConfigureAwait(false);
        }
    }

    private async Task SweepAsync()
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(Math.Clamp(_options.KeepAliveSeconds, 1, 5)));
        try
        {
            while (await timer.WaitForNextTickAsync(_stopping.Token).ConfigureAwait(false))
            {
                OpenCodeAgentProcess[] expired;
                bool pressure = _memory?.ShouldReclaimIdle() == true;
                lock (_gate)
                {
                    expired = _kept.Values.Where(process => pressure || !process.IsAlive || DateTimeOffset.UtcNow >= process.IdleDeadline).ToArray();
                    foreach (OpenCodeAgentProcess process in expired)
                    {
                        _kept.Remove(process.Owner);
                    }
                }
                foreach (OpenCodeAgentProcess process in expired)
                {
                    await DestroyAsync(process).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
        }
    }

    private static bool OwnsHome(OpenCodeAgentProcess agent)
    {
        try
        {
            FileInfo ownership = new(Path.Combine(agent.Home, OpenCodeWorkspace.ProcessOwnershipFile));
            if (agent.Generation is null || !ownership.Exists || ownership.LinkTarget is not null) return false;
            return File.ReadAllText(ownership.FullName) == agent.Generation;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task DestroyAsync(OpenCodeAgentProcess agent, bool holdsSessionLease = false)
    {
        using FileStream? lease = agent.OwnerLease;
        // An eviction can run while a different owner is releasing its turn. Never wait for
        // that owner's lock here. The turn holding that lock can reuse or replace the home.
        await using OpenCodeSessionState? borrowed = holdsSessionLease ? null : TryLockForCleanup(agent.Owner);
        bool canClean = (holdsSessionLease || borrowed is not null) && OwnsHome(agent);
        await DestroyAsync(agent.Client, agent.Process, agent.Home, agent.Persisted, canClean, agent.Cgroup).ConfigureAwait(false);
    }

    private OpenCodeSessionState? TryLockForCleanup(string owner)
    {
        try
        {
            return OpenCodeSessionState.TryAcquire(owner);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            OpenCodeLog.CleanupFailure(_logger, "workspace", error.GetType().Name);
            return null;
        }
    }

    private async Task DestroyAsync(AcpClient? client, AcpProcess? process, string home,
        bool preserveState = false, bool canClean = true, OpenCodeCgroupController? cgroup = null)
    {
        await OpenCodeProcess.StopAsync(client, process, _logger).ConfigureAwait(false);
        // 进程树已停止后回收 cgroup 子组（组内无残留进程才能移除）。
        cgroup?.Dispose();
        if (!canClean) return;
        if (preserveState)
        {
            // 已提交的原生会话状态留在主目录里；进程运行期目录不再需要，随进程一并回收。
            OpenCodeWorkspace.ReleaseRuntimeState(home, _logger);
            return;
        }
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(home))
                {
                    Directory.Delete(home, recursive: true);
                }
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (attempt == 2)
                {
                    OpenCodeLog.CleanupFailure(_logger, "workspace", error.GetType().Name);
                    return;
                }
                await Task.Delay(100).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        OpenCodeAgentProcess[] remaining;
        lock (_gate)
        {
            _disposed = true;
            remaining = _kept.Values.ToArray();
            _kept.Clear();
        }
        _stopping.Cancel();
        await _sweep.ConfigureAwait(false);
        foreach (OpenCodeAgentProcess process in remaining)
        {
            await DestroyAsync(process).ConfigureAwait(false);
        }
        _stopping.Dispose();
    }
}
