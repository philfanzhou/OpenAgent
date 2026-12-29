using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Framework.ObjectStorage;

internal sealed class S3FileObjectStore : IFileObjectStore
{
    private readonly IAmazonS3 _s3;
    private readonly FileObjectStorageOptions _options;

    public S3FileObjectStore(IAmazonS3 s3, IOptions<FileObjectStorageOptions> options)
    {
        _s3 = s3;
        _options = options.Value;
    }

    public async Task<FileObjectReference> WriteAsync(
        FileObjectWriteRequest request,
        Stream content,
        CancellationToken cancellationToken)
    {
        string objectKey = CreateObjectKey(request);
        var put = new PutObjectRequest
        {
            BucketName = _options.BucketName,
            Key = objectKey,
            InputStream = content,
            AutoCloseStream = false,
            ContentType = request.MediaType
        };
        put.Metadata["sha256"] = request.Sha256;

        try
        {
            await _s3.PutObjectAsync(put, cancellationToken).ConfigureAwait(false);
            return new FileObjectReference { ObjectKey = objectKey };
        }
        catch (Exception exception) when (exception is AmazonServiceException or AmazonClientException)
        {
            throw StorageUnavailable(exception);
        }
    }

    public Task<byte[]> ReadAsync(string objectKey, CancellationToken cancellationToken) =>
        ReadAsyncCore(objectKey, maxBytes: null, cancellationToken);

    public Task<byte[]> ReadAsync(
        string objectKey,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        if (maxBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        }

        return ReadAsyncCore(objectKey, maxBytes, cancellationToken);
    }

    public async Task<byte[]> ReadPrefixAsync(string objectKey, int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        using MemoryStream buffer = new();
        await CopyAsync(objectKey, buffer, limit, cancellationToken, new ByteRange(0, limit - 1)).ConfigureAwait(false);
        return buffer.ToArray();
    }

    private async Task<byte[]> ReadAsyncCore(string objectKey, long? maxBytes, CancellationToken cancellationToken)
    {
        using MemoryStream buffer = new();
        await CopyAsync(objectKey, buffer, maxBytes, cancellationToken).ConfigureAwait(false);
        return buffer.ToArray();
    }

    public Task CopyToAsync(string objectKey, Stream destination, long maxBytes, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        return CopyAsync(objectKey, destination, maxBytes, cancellationToken);
    }

    private async Task CopyAsync(string objectKey, Stream destination, long? maxBytes, CancellationToken cancellationToken, ByteRange? range = null)
    {
        try
        {
            using GetObjectResponse response = range == null
                ? await _s3.GetObjectAsync(_options.BucketName, objectKey, cancellationToken).ConfigureAwait(false)
                : await _s3.GetObjectAsync(new GetObjectRequest
                {
                    BucketName = _options.BucketName, Key = objectKey, ByteRange = range
                }, cancellationToken).ConfigureAwait(false);
            if (maxBytes.HasValue && response.ContentLength > maxBytes.Value)
            {
                throw new AgentException(
                    AgentErrorCode.InvalidRequest,
                    $"File object '{objectKey}' exceeds the configured {maxBytes.Value} byte limit.");
            }

            await using Stream input = response.ResponseStream;
            long remaining = maxBytes.GetValueOrDefault(long.MaxValue);
            byte[] chunk = new byte[64 * 1024];
            while (true)
            {
                int readLength = maxBytes.HasValue
                    ? (int)Math.Min(
                        chunk.Length,
                        remaining == long.MaxValue ? chunk.Length : remaining + 1)
                    : chunk.Length;
                int read = await input.ReadAsync(chunk.AsMemory(0, readLength), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                if (maxBytes.HasValue && read > remaining)
                {
                    throw new AgentException(
                        AgentErrorCode.InvalidRequest,
                        $"File object '{objectKey}' exceeds the configured {maxBytes} byte limit.");
                }

                await destination.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                remaining -= read;
            }
        }
        catch (AmazonS3Exception exception) when (range != null && exception.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // The only range starts at byte zero. An empty object has no satisfiable prefix.
        }
        catch (Exception exception) when (exception is AmazonServiceException or AmazonClientException)
        {
            throw StorageUnavailable(exception);
        }
    }

    public async Task DeleteAsync(string objectKey, CancellationToken cancellationToken)
    {
        try
        {
            await _s3.DeleteObjectAsync(_options.BucketName, objectKey, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is AmazonServiceException or AmazonClientException)
        {
            throw new AgentException(
                AgentErrorCode.DependencyUnavailable,
                "File object cleanup failed.",
                details: exception.Message,
                innerException: exception);
        }
    }

    private static AgentException StorageUnavailable(Exception exception) =>
        new(
            AgentErrorCode.DependencyUnavailable,
            "File object storage is unavailable.",
            details: exception.Message,
            innerException: exception);

    private string CreateObjectKey(FileObjectWriteRequest request)
    {
        string root = $"{_options.KeyPrefix.Trim('/')}/tenants/{FileObjectTenantScope.CreatePartition(request.TenantId)}";
        if (request.Scope == FileObjectScope.User)
        {
            root += $"/users/{FileObjectTenantScope.CreatePartition(request.UserId)}";
        }
        else if (request.Scope != FileObjectScope.Tenant)
        {
            throw new InvalidOperationException($"Unsupported file object scope '{request.Scope}'.");
        }

        if (!string.IsNullOrWhiteSpace(request.ObjectKeyPrefix))
        {
            return $"{root}/{NormalizePath(request.ObjectKeyPrefix!)}/{NormalizePath(request.FileName)}";
        }

        string extension = Path.GetExtension(request.FileName).ToLowerInvariant();
        return $"{root}/{request.FileId}{extension}";
    }

    private static string NormalizePath(string value)
    {
        string normalized = value.Replace('\\', '/').Trim('/');
        if (string.IsNullOrWhiteSpace(normalized)
            || normalized.Split('/').Any(segment => segment is "" or "." or ".."))
        {
            throw new InvalidOperationException("Object storage path is invalid.");
        }
        return normalized;
    }
}
