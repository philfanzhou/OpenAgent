using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Runtime.OpenCode;

namespace OpenAgent.Runtime;

internal sealed class AccountMemory(IOptions<OpenCodeOptions> options) : IAccountMemory
{
    private string Location(string tenant, string user)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant);
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        byte[] key = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { tenant, user }));
        return Path.Combine(options.Value.SessionStateRoot, "account-memory", Convert.ToHexStringLower(key));
    }

    public async Task<string?> ReadAsync(string tenant, string user, CancellationToken ct)
    {
        string path = Location(tenant, user);
        if (!File.Exists(path)) return null;
        OpenCodeWorkspace.RejectLink(new DirectoryInfo(options.Value.SessionStateRoot));
        OpenCodeWorkspace.RejectLink(new DirectoryInfo(Path.GetDirectoryName(path)!));
        OpenCodeWorkspace.RejectLink(new FileInfo(path));
        try { return await File.ReadAllTextAsync(path, ct).ConfigureAwait(false); }
        catch (FileNotFoundException) { return null; }
    }

    public async Task WriteAsync(string tenant, string user, string? note, CancellationToken ct)
    {
        string path = Location(tenant, user);
        OpenCodeWorkspace.CreatePrivateDirectory(options.Value.SessionStateRoot);
        OpenCodeWorkspace.CreatePrivateDirectory(Path.GetDirectoryName(path)!);
        if (string.IsNullOrWhiteSpace(note)) { File.Delete(path); return; }
        string temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(temp, note, ct).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
