using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace OpenAgent.Runtime.OpenCode;

/// <summary>Single-writer, crash-safe pointer to a committed native session on durable local storage.</summary>
internal sealed class OpenCodeSessionState : IAsyncDisposable
{
    private readonly string _parent;
    private readonly FileStream _lease;
    private string ManifestPath => Path.Combine(_parent, "committed-session.json");

    internal OpenCodeSessionState(string parent)
    {
        _parent = parent;
        string path = Path.Combine(parent, "session.lock");
        if (File.Exists(path)) OpenCodeWorkspace.RejectLink(new FileInfo(path));
        FileStreamOptions leaseOptions = new()
        {
            Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows()) leaseOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        _lease = new FileStream(path, leaseOptions);
    }

    internal static async Task<OpenCodeSessionState> AcquireAsync(string parent, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            OpenCodeSessionState? state = TryAcquire(parent);
            if (state is not null) return state;
            await Task.Delay(25, ct).ConfigureAwait(false);
        }
    }

    internal static OpenCodeSessionState? TryAcquire(string parent)
    {
        try
        {
            return new OpenCodeSessionState(parent);
        }
        catch (IOException error) when (OpenCodeOwnerLease.IsLockContention(error))
        {
            return null;
        }
    }

    internal async Task<Snapshot?> TakeAsync(string key, string? checkpoint, CancellationToken ct, string? sharedKey = null)
    {
        if (!File.Exists(ManifestPath)) return null;
        OpenCodeWorkspace.RejectLink(new FileInfo(ManifestPath));
        Snapshot? snapshot;
        try
        {
            await using FileStream stream = File.OpenRead(ManifestPath);
            snapshot = await JsonSerializer.DeserializeAsync<Snapshot>(stream, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            snapshot = null;
        }
        // Invalidate before native state is mutated. A crash or failed platform commit cannot reuse it.
        File.Delete(ManifestPath);
        if (snapshot is null || snapshot.Key != key || string.IsNullOrEmpty(checkpoint)
            || snapshot.Checkpoint != checkpoint || string.IsNullOrWhiteSpace(snapshot.SessionId)
            || snapshot.SharedKey is not null && snapshot.SharedKey != sharedKey
            || !OpenCodeWorkspace.IsProcessHomeName(snapshot.Home)) return null;
        string home = Path.Combine(_parent, snapshot.Home);
        if (!Directory.Exists(home)) return null;
        OpenCodeWorkspace.CreatePrivateDirectory(home);
        return snapshot;
    }

    /// <summary>Only the native resume pointer is optional. The caller has already committed platform history.</summary>
    internal async Task<bool> TryCommitAsync(Snapshot snapshot, ILogger logger, string traceId, CancellationToken ct)
    {
        string temporary = Path.Combine(_parent, "checkpoint-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            FileStreamOptions writeOptions = new()
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough
            };
            if (!OperatingSystem.IsWindows()) writeOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (FileStream stream = new(temporary, writeOptions))
            {
                await JsonSerializer.SerializeAsync(stream, snapshot, cancellationToken: ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, ManifestPath, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            OpenCodeLog.CheckpointWriteFailed(logger, traceId, error.GetType().Name);
            return false;
        }
        finally
        {
            TryDeleteFile(temporary, logger);
        }
    }

    // Cleanup must not mask a platform commit failure or turn a saved response into a streaming error.
    // TakeAsync still requires successful invalidation before changing any existing native session.
    internal void Invalidate(ILogger logger) => TryDeleteFile(ManifestPath, logger);

    private static void TryDeleteFile(string path, ILogger logger)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            OpenCodeLog.CleanupFailure(logger, "checkpoint", error.GetType().Name);
        }
    }

    public ValueTask DisposeAsync() => _lease.DisposeAsync();
    internal sealed record Snapshot(
        string Key, string Home, string SessionId, string Checkpoint, string ToolSchema,
        string[]? ReportedCompactions = null, string? SharedKey = null, int? RuntimeMajor = null);
}
