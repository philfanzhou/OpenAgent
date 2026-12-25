namespace OpenAgent.Contracts.Files;

/// <summary>
/// 已授权的一次下载。仅在响应写出时读取对象，不向调用方暴露存储键。
/// 失败或取消后也不能重用同一次授权。
/// </summary>
public sealed class FileDownload(
    string fileName,
    string mediaType,
    long length,
    Func<Stream, CancellationToken, Task> copy)
{
    private Func<Stream, CancellationToken, Task>? _copy = copy;

    public string FileName { get; } = fileName;
    public string MediaType { get; } = mediaType;
    public long Length { get; } = length;

    public Task CopyToAsync(Stream destination, CancellationToken cancellationToken)
    {
        var write = Interlocked.Exchange(ref _copy, null)
            ?? throw new InvalidOperationException("This file download has already been used.");
        return write(destination, cancellationToken);
    }
}
