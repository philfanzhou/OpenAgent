namespace OpenAgent.Contracts.Files;

public interface IFileObjectStore
{
    Task<FileObjectReference> WriteAsync(
        FileObjectWriteRequest request,
        Stream content,
        CancellationToken cancellationToken);

    Task<byte[]> ReadAsync(string objectKey, CancellationToken cancellationToken);

    /// <summary>
    /// Reads an object without buffering more than <paramref name="maxBytes"/>.
    /// Implementations must reject oversized responses before returning any content.
    /// </summary>
    Task<byte[]> ReadAsync(
        string objectKey,
        long maxBytes,
        CancellationToken cancellationToken);

    /// <summary>Read only the first limit bytes. Stores without prefix support reject oversized objects.</summary>
    Task<byte[]> ReadPrefixAsync(string objectKey, int limit, CancellationToken cancellationToken)
        => ReadAsync(objectKey, limit, cancellationToken);

    Task CopyToAsync(string objectKey, Stream destination, long maxBytes, CancellationToken cancellationToken);

    Task DeleteAsync(string objectKey, CancellationToken cancellationToken);
}
