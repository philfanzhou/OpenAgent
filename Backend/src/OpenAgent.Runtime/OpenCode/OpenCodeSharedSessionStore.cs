using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using OpenAgent.Runtime.Acp.Rpc;

namespace OpenAgent.Runtime.OpenCode;

internal static class OpenCodeSharedSessionStore
{
    internal const string RootName = ".shared";
    private const string IndexName = "session-retention";

    internal static void Touch(string home, string sessionId, ILogger logger)
    {
        try
        {
            string index = Path.Combine(home, IndexName);
            OpenCodeWorkspace.CreatePrivateDirectory(index);
            string path = EntryPath(home, sessionId);
            FileInfo entry = new(path);
            if (entry.Exists || entry.LinkTarget is not null) OpenCodeWorkspace.RejectLink(entry);
            string temporary = Path.Combine(index, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllText(temporary, sessionId);
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            OpenCodeLog.CleanupFailure(logger, "shared-session-index", error.GetType().Name);
        }
    }

    internal static async Task DeleteAsync(OpenCodeAgentProcess process, string sessionId, ILogger logger, CancellationToken ct)
    {
        if (process.Initialized.AgentCapabilities?.SessionCapabilities?.Delete is null || !process.IsAlive) return;
        try
        {
            await process.Client.DeleteSessionAsync(sessionId, ct).ConfigureAwait(false);
            File.Delete(EntryPath(process.Home, sessionId));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or AcpRpcException
            or OperationCanceledException or ObjectDisposedException)
        {
            OpenCodeLog.CleanupFailure(logger, "shared-session", error.GetType().Name);
        }
    }

    internal static async Task PruneAsync(
        OpenCodeAgentProcess process, int retentionDays, ILogger logger, CancellationToken ct)
    {
        if (retentionDays == 0 || process.Initialized.AgentCapabilities?.SessionCapabilities?.Delete is null) return;
        try
        {
            string index = Path.Combine(process.Home, IndexName);
            if (!Directory.Exists(index)) return;
            OpenCodeWorkspace.RejectLink(new DirectoryInfo(index));
            DateTime cutoff = DateTime.UtcNow.AddDays(-retentionDays);
            foreach (FileInfo entry in Entries(index).Where(entry => entry.LastWriteTimeUtc < cutoff).Take(16))
            {
                if (ct.IsCancellationRequested) return;
                OpenCodeWorkspace.RejectLink(entry);
                string sessionId = await File.ReadAllTextAsync(entry.FullName, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(sessionId))
                {
                    await DeleteAsync(process, sessionId, logger, ct).ConfigureAwait(false);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            OpenCodeLog.CleanupFailure(logger, "shared-session-index", error.GetType().Name);
        }
    }

    internal static DateTime? LastCheckpointWriteUtc(string home)
    {
        string index = Path.Combine(home, IndexName);
        if (!Directory.Exists(index)) return null;
        OpenCodeWorkspace.RejectLink(new DirectoryInfo(index));
        return Entries(index).Select(file => (DateTime?)file.LastWriteTimeUtc).Max();
    }

    private static IEnumerable<FileInfo> Entries(string index) =>
        new DirectoryInfo(index).EnumerateFiles()
            .Where(file => file.Name.Length == 64 && file.Name.All(char.IsAsciiHexDigitLower));

    private static string EntryPath(string home, string sessionId) =>
        Path.Combine(home, IndexName, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId))));
}
