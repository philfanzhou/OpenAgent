using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Runtime.Acp.Client;
using OpenAgent.Runtime.Acp.Processes;
using OpenAgent.Runtime.Acp.Protocol;

namespace OpenAgent.Runtime.OpenCode;

/// <summary>独占的进程与工作区；创建、复用和销毁始终使用同一个生命周期。</summary>
internal sealed class OpenCodeAgentProcess(
    AcpProcess process, AcpClient client, InitializeResponse initialized, string key, string home)
{
    internal AcpProcess Process { get; } = process;
    internal AcpClient Client { get; } = client;
    internal InitializeResponse Initialized { get; } = initialized;
    internal string Key { get; } = key;
    internal string Owner { get; } = Path.GetDirectoryName(home)!;
    internal string Home { get; } = home;
    internal string Workspace { get; } = Path.Combine(home, "workspace");
    internal DateTimeOffset IdleDeadline;
    internal int Sessions;
    internal string? SessionId;
    internal string? HistoryCheckpoint;
    internal string? ToolSchema;
    internal bool Persisted;
    internal FileStream? OwnerLease { get; init; }
    internal string? Generation { get; init; }
    internal HashSet<string> ReportedCompactions { get; set; } = [];
    internal bool IsAlive => !Process.Exit.IsCompleted && !Client.Connection.Completion.IsCompleted;
}

/// <summary>每个会话保留一个空闲进程；池满时回收最久未使用者，工作区随进程回收。</summary>
internal sealed class OpenCodeProcessKeeper : IAsyncDisposable
{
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

    public OpenCodeProcessKeeper(IOptions<OpenCodeOptions> options, ILogger<OpenCodeProcessKeeper> logger)
    {
        _options = options.Value;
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
            if (cached.Key == key && cached.IsAlive && DateTimeOffset.UtcNow < cached.IdleDeadline && OwnsHome(cached))
            {
                lock (_gate) { _reused++; }
                return cached;
            }
            await DestroyAsync(cached, holdsSessionLease: true).ConfigureAwait(false);
        }

        string home = Path.Combine(parent, restored?.Home ?? "p-" + Guid.NewGuid().ToString("N"));
        string generation = Guid.NewGuid().ToString("N");
        AcpProcess? process = null;
        AcpClient? client = null;
        try
        {
            // 同一归属目录只保留本轮使用的主目录：换键、检查点变化或恢复失败留下的旧主目录已不可复用。
            foreach (string sibling in Directory.EnumerateDirectories(parent, "p-*"))
            {
                string name = Path.GetFileName(sibling);
                if (!OpenCodeWorkspace.IsProcessHomeName(name) || name == Path.GetFileName(home)) continue;
                Exception? failure = OpenCodeWorkspace.TryDelete(sibling);
                if (failure is not null) OpenCodeLog.CleanupFailure(_logger, "workspace", failure.GetType().Name);
            }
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
            process = AcpProcess.Start(start);
            client = new AcpClient(process.Transport, options: new()
            {
                RequestTimeout = TimeSpan.FromSeconds(_options.RequestTimeoutSeconds)
            });
            InitializeResponse initialized = await client.InitializeAsync(new("OpenAgent", "1"), ct).ConfigureAwait(false);
            return new OpenCodeAgentProcess(process, client, initialized, key, home)
            {
                OwnerLease = OpenCodeOwnerLease.Pin(parent),
                Generation = generation,
                SessionId = restored?.SessionId, HistoryCheckpoint = restored?.Checkpoint, ToolSchema = restored?.ToolSchema,
                ReportedCompactions = (restored?.ReportedCompactions ?? []).ToHashSet(StringComparer.Ordinal)
            };
        }
        catch
        {
            // 恢复路径的 home 承载已提交的原生会话状态：启动失败时保留，防止误删检查点。
            await DestroyAsync(client, process, home, restored is not null).ConfigureAwait(false);
            throw;
        }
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
                lock (_gate)
                {
                    expired = _kept.Values.Where(process => !process.IsAlive || DateTimeOffset.UtcNow >= process.IdleDeadline).ToArray();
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
        await DestroyAsync(agent.Client, agent.Process, agent.Home, agent.Persisted, canClean).ConfigureAwait(false);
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

    private async Task DestroyAsync(AcpClient? client, AcpProcess? process, string home, bool preserveState = false, bool canClean = true)
    {
        foreach (IAsyncDisposable? resource in new IAsyncDisposable?[] { client, process })
        {
            if (resource is null)
            {
                continue;
            }
            try { await resource.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { OpenCodeLog.CleanupFailure(_logger, resource.GetType().Name, error.GetType().Name); }
        }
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
