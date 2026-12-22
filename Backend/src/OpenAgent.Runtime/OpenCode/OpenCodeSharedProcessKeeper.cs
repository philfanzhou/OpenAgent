using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Runtime.Acp.Client;
using OpenAgent.Runtime.Acp.Processes;
using OpenAgent.Runtime.Acp.Protocol;

namespace OpenAgent.Runtime.OpenCode;

/// <summary>Shares a process only within one trusted launch identity. Each lease owns one turn slot.</summary>
internal sealed class OpenCodeSharedProcessKeeper : IAsyncDisposable
{
    private readonly IMemoryLoadSource? _memory;
    private readonly OpenCodeOptions _options;
    private readonly ILogger<OpenCodeSharedProcessKeeper> _logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _sweep;
    private TaskCompletionSource _changed = NewSignal();
    private bool _disposed;

    public OpenCodeSharedProcessKeeper(IOptions<OpenCodeOptions> options, ILogger<OpenCodeSharedProcessKeeper> logger, IMemoryLoadSource? memory = null)
    {
        _options = options.Value;
        _memory = memory;
        _logger = logger;
        _sweep = _options.SharedSessionsPerProcess > 1 && _options.KeepAliveSeconds > 0
            ? SweepAsync() : Task.CompletedTask;
    }

    internal int KeptCount
    {
        get
        {
            lock (_gate)
            {
                return _entries.Values.Count(entry => entry.Active == 0 && !entry.Draining && entry.IsReady);
            }
        }
    }

    internal async Task<Lease?> AcquireAsync(
        string key, OpenCodeLaunchSpec launch, RuntimeInvocation invocation, CancellationToken ct)
    {
        string root = Path.Combine(_options.SessionStateRoot, OpenCodeSharedSessionStore.RootName);
        string home = Path.Combine(root, key);
        ModelModality modality = invocation.Profile.Model.Modality;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            bool pressure = _memory?.ShouldReclaimIdle() == true;
            Entry? acquired = null;
            Task changed;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                DateTimeOffset now = DateTimeOffset.UtcNow;
                if (_entries.TryGetValue(home, out Entry? entry))
                {
                    // Drain the old worker before reopening the same native database with new modalities.
                    if (!entry.Draining && (entry.Modality != modality || entry.IsUnavailable
                        || entry.Active == 0 && now >= entry.IdleDeadline))
                    {
                        DrainLocked(entry);
                    }
                    if (!entry.Draining && entry.Active < _options.SharedSessionsPerProcess)
                    {
                        acquired = entry;
                    }
                }
                else
                {
                    bool full = _entries.Count >= _options.MaxSharedProcesses;
                    Entry? idle = full || pressure
                        ? _entries.Values.Where(candidate => candidate.Active == 0 && !candidate.Draining)
                            .MinBy(candidate => candidate.IdleDeadline)
                        : null;
                    if (idle is not null)
                    {
                        DrainLocked(idle);
                    }
                    else if (!full)
                    {
                        acquired = new Entry(home, modality, Task.Run(() => StartAsync(home, launch, invocation)));
                        _entries.Add(home, acquired);
                    }
                }

                if (acquired is not null)
                {
                    acquired.Active++;
                    acquired.Uses++;
                    if (acquired.Uses >= _options.MaxSessionsPerProcess)
                    {
                        acquired.Draining = true;
                    }
                }
                changed = _changed.Task;
            }

            if (acquired is null)
            {
                await changed.WaitAsync(ct).ConfigureAwait(false);
                continue;
            }

            try
            {
                Worker? worker = await acquired.Started.WaitAsync(ct).ConfigureAwait(false);
                if (worker is not null)
                {
                    return new Lease(this, acquired, worker.Agent);
                }
            }
            catch
            {
                await ReleaseAsync(acquired, healthy: ct.IsCancellationRequested).ConfigureAwait(false);
                throw;
            }
            // Another Engine can own the native database on a shared volume.
            await ReleaseAsync(acquired, healthy: false).ConfigureAwait(false);
            return null;
        }
    }

    private async Task<Worker?> StartAsync(
        string home, OpenCodeLaunchSpec launch, RuntimeInvocation invocation)
    {
        using CancellationTokenSource startup = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        startup.CancelAfter(TimeSpan.FromSeconds(_options.RequestTimeoutSeconds));
        OpenCodeWorkspace.CreatePrivateDirectory(Path.GetDirectoryName(home)!);
        FileStream owner = await OpenCodeOwnerLease.AcquireAsync(home, startup.Token).ConfigureAwait(false);
        OpenCodeSessionState? databaseLease = null;
        AcpProcess? process = null;
        AcpClient? client = null;
        OpenCodeAgentProcess? agent = null;
        bool started = false;
        try
        {
            databaseLease = OpenCodeSessionState.TryAcquire(home);
            if (databaseLease is null) return null;
            (process, client, InitializeResponse initialized) = await OpenCodeProcess.StartAsync(
                OpenCodeProcess.Create(launch, invocation, _options.AllowedNativeTools, home), new()
                {
                    RequestTimeout = TimeSpan.FromSeconds(_options.RequestTimeoutSeconds),
                    MaxSessions = _options.SharedSessionsPerProcess,
                    IsolateSessionFailures = true
                }, _logger, startup.Token).ConfigureAwait(false);
            agent = new OpenCodeAgentProcess(process, client, initialized, string.Empty, home)
            {
                // 共享进程下内存限额不可归因单任务：OpenCodeRuntime 在 MemoryLimitMegabytes>0 时不走共享池，
                // 此处仅 CPU 限速（防干扰性目的，按进程限已足够）会生效。
                Cgroup = OpenCodeCgroupController.TryCreate(_options, process.Id, process.Kill, _logger)
            };
            if (!agent.CanResumeSession) return null;
            using CancellationTokenSource prune = CancellationTokenSource.CreateLinkedTokenSource(startup.Token);
            prune.CancelAfter(TimeSpan.FromSeconds(2));
            await OpenCodeSharedSessionStore.PruneAsync(agent, _options.SessionStateRetentionDays, _logger, prune.Token)
                .ConfigureAwait(false);
            started = true;
            return new Worker(agent, owner, databaseLease);
        }
        catch (OperationCanceledException) when (!_stopping.IsCancellationRequested)
        {
            throw new IOException("OpenCode shared process initialization timed out.");
        }
        finally
        {
            if (!started)
            {
                try
                {
                    await OpenCodeProcess.StopAsync(client, process, _logger).ConfigureAwait(false);
                    agent?.Cgroup?.Dispose();
                }
                finally
                {
                    if (databaseLease is not null) await databaseLease.DisposeAsync().ConfigureAwait(false);
                    owner.Dispose();
                }
            }
        }
    }

    private ValueTask ReleaseAsync(Entry entry, bool healthy)
    {
        Task? retirement;
        lock (_gate)
        {
            entry.Active--;
            if (!healthy)
            {
                entry.Draining = true;
            }

            if (entry.Active == 0)
            {
                entry.IdleDeadline = DateTimeOffset.UtcNow.AddSeconds(_options.KeepAliveSeconds);
                if (entry.Draining || _options.KeepAliveSeconds == 0)
                {
                    DrainLocked(entry);
                }
            }
            SignalLocked();
            retirement = entry.Retiring;
        }
        return retirement is null ? ValueTask.CompletedTask : new ValueTask(retirement);
    }

    private void StopAccepting(Entry entry)
    {
        lock (_gate)
        {
            DrainLocked(entry);
            SignalLocked();
        }
    }

    private void DrainLocked(Entry entry, bool shutdown = false)
    {
        entry.Draining = true;
        if (entry.Retiring is null && (entry.Active == 0 || shutdown))
        {
            entry.Retiring = Task.Run(() => RetireAsync(entry));
        }
    }

    private async Task RetireAsync(Entry entry)
    {
        try
        {
            Worker? worker;
            try
            {
                worker = await entry.Started.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // StartAsync has already released the failed launch's resources.
                return;
            }
            if (worker is null) return;

            using (worker.OwnerLease)
            await using (worker.DatabaseLease)
            {
                await OpenCodeProcess.StopAsync(worker.Agent.Client, worker.Agent.Process, _logger).ConfigureAwait(false);
                // 进程树已停止后回收 cgroup 子组（组内无残留进程才能移除）。
                worker.Agent.Cgroup?.Dispose();
                OpenCodeWorkspace.ReleaseRuntimeState(entry.Home, _logger);
            }
        }
        finally
        {
            lock (_gate)
            {
                _entries.Remove(entry.Home);
                SignalLocked();
            }
        }
    }

    private async Task SweepAsync()
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(Math.Clamp(_options.KeepAliveSeconds, 1, 5)));
        try
        {
            while (await timer.WaitForNextTickAsync(_stopping.Token).ConfigureAwait(false))
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                bool pressure = _memory?.ShouldReclaimIdle() == true;
                lock (_gate)
                {
                    foreach (Entry entry in _entries.Values)
                    {
                        if (entry.Active == 0 && (pressure || now >= entry.IdleDeadline || entry.IsUnavailable))
                        {
                            DrainLocked(entry);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
    }

    private void SignalLocked()
    {
        _changed.TrySetResult();
        _changed = NewSignal();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async ValueTask DisposeAsync()
    {
        Task[] retiring;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (Entry entry in _entries.Values) DrainLocked(entry, shutdown: true);
            retiring = _entries.Values.Select(entry => entry.Retiring!).ToArray();
            SignalLocked();
        }
        _stopping.Cancel();
        await _sweep.ConfigureAwait(false);
        await Task.WhenAll(retiring).ConfigureAwait(false);
        _stopping.Dispose();
    }

    internal sealed class Lease(OpenCodeSharedProcessKeeper keeper, Entry entry, OpenCodeAgentProcess agent)
    {
        private int _released;
        internal OpenCodeAgentProcess Agent { get; } = agent;

        internal void StopAccepting() => keeper.StopAccepting(entry);

        internal ValueTask ReleaseAsync(bool healthy) => Interlocked.Exchange(ref _released, 1) == 0
            ? keeper.ReleaseAsync(entry, healthy) : ValueTask.CompletedTask;
    }

    internal sealed class Entry(string home, ModelModality modality, Task<Worker?> started)
    {
        internal string Home { get; } = home;
        internal ModelModality Modality { get; } = modality;
        internal Task<Worker?> Started { get; } = started;
        internal bool IsReady => Started.IsCompletedSuccessfully && Started.Result is { IsAlive: true };
        internal bool IsUnavailable => Started.IsCompleted && !IsReady;
        internal Task? Retiring;
        internal int Active;
        internal int Uses;
        internal bool Draining;
        internal DateTimeOffset IdleDeadline;
    }

    internal sealed record Worker(OpenCodeAgentProcess Agent, FileStream OwnerLease, OpenCodeSessionState DatabaseLease)
    {
        internal bool IsAlive => Agent.IsAlive;
    }
}
