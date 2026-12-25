using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OpenAgent.Runtime.OpenCode;
using Xunit;

namespace OpenAgent.Runtime.Tests;

public sealed class OpenCodeSessionStateTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "acp-checkpoint-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("key", "committed", true)]
    [InlineData("different-model", "committed", false)]
    [InlineData("key", "new-version", false)]
    public async Task Take_AfterRestart_RequiresExactIdentityAndCheckpoint(string key, string checkpoint, bool expected)
    {
        OpenCodeWorkspace.CreatePrivateDirectory(_root);
        string home = "p-" + Guid.NewGuid().ToString("N");
        OpenCodeWorkspace.CreatePrivateDirectory(Path.Combine(_root, home));
        await File.WriteAllTextAsync(Path.Combine(_root, "committed-session.json"), JsonSerializer.Serialize(
            new OpenCodeSessionState.Snapshot("key", home, "native-session", "committed", "schema")));
        await using (OpenCodeSessionState state = new(_root))
        {
            OpenCodeSessionState.Snapshot? restored = await state.TakeAsync(key, checkpoint, CancellationToken.None);
            Assert.Equal(expected, restored is not null);
            if (restored is not null) Assert.Equal("native-session", restored.SessionId);
        }
        // A crash after acquisition cannot restore mutable, uncommitted native state.
        await using OpenCodeSessionState restarted = new(_root);
        Assert.Null(await restarted.TakeAsync("key", "committed", CancellationToken.None));
    }

    [Fact]
    public async Task TryCommitAsync_ManifestWriteBlocked_DiscardsTemporaryFileAndAllowsRecovery()
    {
        OpenCodeWorkspace.CreatePrivateDirectory(_root);
        string home = "p-" + Guid.NewGuid().ToString("N");
        OpenCodeWorkspace.CreatePrivateDirectory(Path.Combine(_root, home));
        OpenCodeSessionState.Snapshot snapshot = new("key", home, "session", "version", "schema");
        string blocker = Path.Combine(_root, "committed-session.json");
        Directory.CreateDirectory(blocker);
        await using OpenCodeSessionState state = new(_root);

        Assert.False(await state.TryCommitAsync(snapshot, NullLogger.Instance, "trace", default));
        state.Invalidate(NullLogger.Instance);
        Assert.Empty(Directory.GetFiles(_root, "checkpoint-*.tmp"));
        Assert.Null(await state.TakeAsync("key", "version", default));

        Directory.Delete(blocker);
        Assert.True(await state.TryCommitAsync(snapshot, NullLogger.Instance, "trace", default));
        Assert.Equal(snapshot, await state.TakeAsync("key", "version", default));
    }

    [Fact]
    public async Task TryCommitAsync_Cancelled_PropagatesCancellationAndRemovesTemporaryFile()
    {
        OpenCodeWorkspace.CreatePrivateDirectory(_root);
        await using OpenCodeSessionState state = new(_root);
        OpenCodeSessionState.Snapshot snapshot = new("key", "home", "session", "version", "schema");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            state.TryCommitAsync(snapshot, NullLogger.Instance, "trace", new CancellationToken(true)));
        Assert.Empty(Directory.GetFiles(_root, "checkpoint-*.tmp"));
        Assert.False(File.Exists(Path.Combine(_root, "committed-session.json")));
    }

    [Fact]
    public async Task Lease_SameStateDirectory_RejectsConcurrentWriters()
    {
        OpenCodeWorkspace.CreatePrivateDirectory(_root);
        await using OpenCodeSessionState first = new(_root);
        Assert.Throws<IOException>(() => new OpenCodeSessionState(_root));
    }

    [Fact]
    public async Task AcquireAsync_WaitsUntilCurrentLeaseIsReleased()
    {
        OpenCodeWorkspace.CreatePrivateDirectory(_root);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        Task<OpenCodeSessionState> waiting;
        await using (OpenCodeSessionState first = new(_root))
        {
            waiting = OpenCodeSessionState.AcquireAsync(_root, timeout.Token);
            Assert.False(waiting.IsCompleted);
        }

        await using OpenCodeSessionState next = await waiting;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
