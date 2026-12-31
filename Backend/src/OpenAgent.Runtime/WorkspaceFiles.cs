using System.Buffers;
using System.Security.Cryptography;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Security;
using OpenAgent.Runtime.OpenCode;

namespace OpenAgent.Runtime;

/// <summary>Filesystem side of a turn lease; platform services retain authorization and asset storage.</summary>
internal sealed class WorkspaceFiles : IRuntimeWorkspaceFiles
{
    private readonly string _workspace;

    internal WorkspaceFiles(string workspace)
    {
        _workspace = workspace;
        EnsureDirectory(workspace);
        EnsureDirectory(Path.Combine(workspace, "inputs"));
        EnsureDirectory(Path.Combine(workspace, "outputs"));
    }

    // Filter before session identity, prompt generation and MCP registration use the tool list.
    internal static RuntimeInvocation SelectTools(RuntimeInvocation invocation, IReadOnlyList<string> nativeTools)
    {
        if (invocation.PrepareFilesAsync is null)
        {
            return invocation;
        }
        // Import only yields a workspace path. Keep platform writes unless native output can be delivered.
        string? redundant = nativeTools.Count == 0 ? "import_file" : null;
        if (nativeTools.Contains("write") && invocation.Tools.Any(tool => tool.Name == "publish_files"))
        {
            redundant = "write_file";
        }
        return redundant is null ? invocation
            : invocation with { Tools = invocation.Tools.Where(tool => tool.Name != redundant).ToArray() };
    }

    /// <summary>Write the inline attachment window before binding the optional platform file lease.</summary>
    internal static async Task<RuntimeFilePreparation?> PrepareAsync(string workspace, RuntimeInvocation invocation, CancellationToken ct)
    {
        int index = 0;
        string? uploads = null;
        foreach (RuntimeMessage message in invocation.Messages)
        {
            foreach (RuntimeAttachment attachment in message.Attachments ?? [])
            {
                ct.ThrowIfCancellationRequested();
                uploads ??= Path.Combine(workspace, "uploads");
                EnsureDirectory(uploads);
                FileInfo target = new(Path.Combine(uploads, $"attachment-{++index}{ExtensionFor(attachment.MediaType)}"));
                if (target.Exists || target.LinkTarget is not null) OpenCodeWorkspace.RejectLink(target);
                await File.WriteAllBytesAsync(target.FullName, attachment.Data, ct).ConfigureAwait(false);
            }
        }
        return invocation.PrepareFilesAsync is null ? null
            : await invocation.PrepareFilesAsync(new WorkspaceFiles(workspace), ct).ConfigureAwait(false);
    }

    private static string ExtensionFor(string mediaType)
    {
        ReadOnlySpan<char> value = mediaType.AsSpan();
        int semicolon = value.IndexOf(';');
        if (semicolon >= 0)
        {
            value = value[..semicolon];
        }
        value = value.Trim();
        if (EqualsAsciiIgnoreCase(value, "image/png"))
        {
            return ".png";
        }
        if (EqualsAsciiIgnoreCase(value, "image/jpeg"))
        {
            return ".jpg";
        }
        if (EqualsAsciiIgnoreCase(value, "image/webp"))
        {
            return ".webp";
        }
        return ".bin";
    }

    private static bool EqualsAsciiIgnoreCase(ReadOnlySpan<char> value, ReadOnlySpan<char> expected)
    {
        if (value.Length != expected.Length)
        {
            return false;
        }
        for (int index = 0; index < value.Length; index++)
        {
            char character = value[index];
            if (character == expected[index])
            {
                continue;
            }
            if (character is >= 'A' and <= 'Z')
            {
                character = (char)(character + ('a' - 'A'));
            }
            if (character != expected[index])
            {
                return false;
            }
        }
        return true;
    }

    public async Task<RuntimeWorkspaceFile> RestoreAsync(
        RuntimeFile file, string? outputPath, Func<Stream, CancellationToken, Task> copy, CancellationToken cancellationToken)
    {
        string relative = outputPath ?? InputPath(file);
        string target = outputPath is null
            ? Path.Combine(_workspace, "inputs", file.FileId, SafeName(file.FileName))
            : ResolveOutputPath(outputPath, createParents: true);
        string directory = Path.GetDirectoryName(target)!;
        if (outputPath is null)
        {
            EnsureDirectory(_workspace);
            EnsureDirectory(Path.Combine(_workspace, "inputs"));
            EnsureDirectory(directory);
        }
        RejectExistingLink(target);
        if (File.Exists(target))
        {
            await using FileStream existing = WorkspaceFileHandle.Open(target);
            if (await MatchesAsync(existing, file, cancellationToken).ConfigureAwait(false))
            {
                return new(file, relative);
            }
        }
        string temporary = Path.Combine(directory, ".restore-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (FileStream output = new(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.Asynchronous))
            {
                await copy(output, cancellationToken).ConfigureAwait(false);
                output.Position = 0;
                if (!await MatchesAsync(output, file, cancellationToken).ConfigureAwait(false))
                {
                    throw new AgentException(AgentErrorCode.InvalidRequest, "The restored file failed its integrity check.");
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (outputPath is not null)
            {
                _ = ResolveOutputPath(outputPath, createParents: true);
            }
            RejectExistingLink(target);
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
        return new(file, relative);
    }

    public IEnumerable<string> EnumerateOutputPaths()
    {
        string outputs = Path.Combine(_workspace, "outputs");
        EnsureDirectory(_workspace);
        EnsureDirectory(outputs);
        return Directory.EnumerateFiles(outputs, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Device
        }).Select(path => Path.GetRelativePath(_workspace, path).Replace('\\', '/'));
    }

    private static string InputPath(RuntimeFile file)
    {
        if (!IsValidFileId(file.FileId))
        {
            throw InvalidPath();
        }
        return $"inputs/{file.FileId}/{SafeName(file.FileName)}";
    }

    private static bool IsValidFileId(string fileId)
    {
        if (string.IsNullOrEmpty(fileId))
        {
            return false;
        }
        for (int index = 0; index < fileId.Length; index++)
        {
            char character = fileId[index];
            if (!char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_')
            {
                return false;
            }
        }
        return true;
    }

    private static async Task<bool> MatchesAsync(Stream content, RuntimeFile file, CancellationToken cancellationToken) =>
        content.Length == file.Length
        && Convert.ToHexStringLower(await SHA256.HashDataAsync(content, cancellationToken).ConfigureAwait(false))
            .Equals(file.Sha256, StringComparison.OrdinalIgnoreCase);

    public async Task<RuntimeOutputFile> SnapshotAsync(string relativePath, long maxBytes, CancellationToken cancellationToken)
    {
        if (maxBytes <= 0)
        {
            throw new AgentException(AgentErrorCode.InvalidRequest, "The output byte limit must be positive.");
        }
        string path = ResolveOutputPath(relativePath, createParents: false);
        string snapshots = Path.Combine(Path.GetDirectoryName(_workspace)!, ".file-exchange");
        EnsureDirectory(snapshots);
        FileStream snapshot = new(Path.Combine(snapshots, Guid.NewGuid().ToString("N")), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        try
        {
            await using FileStream source = WorkspaceFileHandle.Open(path);
            long length = source.Length;
            DateTime modified = File.GetLastWriteTimeUtc(path);
            if (length == 0 || length > maxBytes)
            {
                throw new AgentException(AgentErrorCode.InvalidRequest, "The output file is empty or exceeds the file size limit.");
            }
            byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                while (true)
                {
                    int count = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (count == 0)
                    {
                        break;
                    }
                    if (count > maxBytes - snapshot.Length)
                    {
                        throw new AgentException(AgentErrorCode.InvalidRequest, "The output file exceeds the file size limit.");
                    }
                    await snapshot.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                }
                snapshot.Position = 0;
                string hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(snapshot, cancellationToken).ConfigureAwait(false));
                source.Position = 0;
                using IncrementalHash verifier = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long verifiedLength = 0;
                while (true)
                {
                    int count = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (count == 0)
                    {
                        break;
                    }
                    verifiedLength += count;
                    if (verifiedLength > length)
                    {
                        throw new AgentException(AgentErrorCode.InvalidRequest, "The output file changed while being exported.");
                    }
                    verifier.AppendData(buffer, 0, count);
                }
                string verified = Convert.ToHexStringLower(verifier.GetHashAndReset());
                _ = ResolveOutputPath(relativePath, createParents: false);
                if (length != snapshot.Length || source.Length != length || File.GetLastWriteTimeUtc(path) != modified || hash != verified)
                {
                    throw new AgentException(AgentErrorCode.InvalidRequest, "The output file changed while being exported. Finish writing it before retrying.");
                }
                snapshot.Position = 0;
                return new RuntimeOutputFile(Path.GetRelativePath(_workspace, path).Replace('\\', '/'), Path.GetFileName(path), length, hash, snapshot);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch
        {
            await snapshot.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private string ResolveOutputPath(string relative, bool createParents)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Length > 1024 || Path.IsPathRooted(relative)
            || relative.Contains('\\') || relative.Contains(':') || ContainsControlCharacter(relative))
        {
            throw InvalidPath();
        }
        string[] segments = relative.Split('/');
        if (segments.Length < 2 || segments[0] != "outputs")
        {
            throw InvalidPath();
        }
        for (int index = 1; index < segments.Length; index++)
        {
            if (segments[index] is "" or "." or "..")
            {
                throw InvalidPath();
            }
        }
        OpenCodeWorkspace.RejectLink(new DirectoryInfo(_workspace));
        string path = _workspace;
        for (int i = 0; i < segments.Length; i++)
        {
            path = Path.Combine(path, segments[i]);
            RejectExistingLink(path);
            if (createParents)
            {
                // The private outputs root protects ordinary subdirectories created by native tools.
                if (i < segments.Length - 1 && (i == 0 || !Directory.Exists(path)))
                {
                    EnsureDirectory(path);
                }
            }
            else if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            {
                throw InvalidPath();
            }
        }
        return path;
    }

    private static bool ContainsControlCharacter(string value)
    {
        for (int index = 0; index < value.Length; index++)
        {
            if (char.IsControl(value[index]))
            {
                return true;
            }
        }
        return false;
    }

    private static string SafeName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        char[] characters = new char[name.Length];
        for (int index = 0; index < name.Length; index++)
        {
            char character = name[index];
            characters[index] = char.IsControl(character) || "<>:\"/\\|?*".Contains(character)
                ? '_'
                : character;
        }
        string safe = new string(characters);
        safe = safe.Trim().TrimEnd('.');
        if (safe.Length > 120)
        {
            string extension = Path.GetExtension(safe);
            safe = safe[..80] + (extension.Length <= 20 ? extension : string.Empty);
        }
        return string.IsNullOrEmpty(safe) || safe is "." or ".." ? "file" : safe;
    }

    private static void EnsureDirectory(string path) => OpenCodeWorkspace.CreatePrivateDirectory(path);

    private static void RejectExistingLink(string path)
    {
        FileInfo info = new(path);
        if (info.LinkTarget is not null || info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw InvalidPath();
        }
    }

    private static AgentException InvalidPath() => new(AgentErrorCode.InvalidRequest, "The workspace file path is not allowed.");
}
