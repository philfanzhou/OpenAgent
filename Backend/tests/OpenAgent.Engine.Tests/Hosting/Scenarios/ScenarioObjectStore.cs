using OpenAgent.Capabilities.Files.Services;
using OpenAgent.Contracts.Files;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>统计本地对象存储读取次数，用于断言 Skill 包缓存命中与租户隔离。</summary>
internal sealed class ScenarioObjectStore(string root) : IFileObjectStore
{
    private readonly LocalFileObjectStore _inner = new(root);
    private int _reads;

    internal string Root { get; } = root;
    internal int TotalReads => Volatile.Read(ref _reads);

    public Task<FileObjectReference> WriteAsync(FileObjectWriteRequest request, Stream content, CancellationToken cancellationToken) =>
        _inner.WriteAsync(request, content, cancellationToken);

    public Task<byte[]> ReadAsync(string objectKey, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _reads);
        return _inner.ReadAsync(objectKey, cancellationToken);
    }

    public Task<byte[]> ReadAsync(string objectKey, long maxBytes, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _reads);
        return _inner.ReadAsync(objectKey, maxBytes, cancellationToken);
    }

    public Task<byte[]> ReadPrefixAsync(string objectKey, int limit, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _reads);
        return _inner.ReadPrefixAsync(objectKey, limit, cancellationToken);
    }

    public Task CopyToAsync(string objectKey, Stream destination, long maxBytes, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _reads);
        return _inner.CopyToAsync(objectKey, destination, maxBytes, cancellationToken);
    }

    public Task DeleteAsync(string objectKey, CancellationToken cancellationToken) => _inner.DeleteAsync(objectKey, cancellationToken);
}
