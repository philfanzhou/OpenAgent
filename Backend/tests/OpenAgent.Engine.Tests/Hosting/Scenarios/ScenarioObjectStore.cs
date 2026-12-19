using OpenAgent.Capabilities.Files.Services;
using OpenAgent.Contracts.Files;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>
/// 包在真实 LocalFileObjectStore 外的计数器：按对象键记录读取次数，
/// 用于断言 Skill 包是否命中进程级缓存，以及跨租户对象键是否被读取。
/// </summary>
internal sealed class ScenarioObjectStore(string root) : IFileObjectStore
{
    private readonly LocalFileObjectStore _inner = new(root);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _reads = new(StringComparer.Ordinal);

    internal string Root { get; } = root;

    internal IReadOnlyDictionary<string, int> Reads => _reads;

    internal int TotalReads => _reads.Values.Sum();

    private void Count(string objectKey) => _reads.AddOrUpdate(objectKey, 1, (_, count) => count + 1);

    public async Task<FileObjectReference> WriteAsync(FileObjectWriteRequest request, Stream content, CancellationToken cancellationToken)
    {
        FileObjectReference reference = await _inner.WriteAsync(request, content, cancellationToken);
        _reads.TryAdd(reference.ObjectKey, 0);
        return reference;
    }

    public async Task<byte[]> ReadAsync(string objectKey, CancellationToken cancellationToken)
    {
        Count(objectKey);
        return await _inner.ReadAsync(objectKey, cancellationToken);
    }

    public async Task<byte[]> ReadAsync(string objectKey, long maxBytes, CancellationToken cancellationToken)
    {
        Count(objectKey);
        return await _inner.ReadAsync(objectKey, maxBytes, cancellationToken);
    }

    public async Task<byte[]> ReadPrefixAsync(string objectKey, int limit, CancellationToken cancellationToken)
    {
        Count(objectKey);
        return await _inner.ReadPrefixAsync(objectKey, limit, cancellationToken);
    }

    public async Task CopyToAsync(string objectKey, Stream destination, long maxBytes, CancellationToken cancellationToken)
    {
        Count(objectKey);
        await _inner.CopyToAsync(objectKey, destination, maxBytes, cancellationToken);
    }

    public Task DeleteAsync(string objectKey, CancellationToken cancellationToken) => _inner.DeleteAsync(objectKey, cancellationToken);
}
