namespace OpenAgent.Contracts.Files;

public interface IFileAssetService
{
    Task<FileAsset> UploadAsync(
        FileAssetCreateRequest request,
        Stream content,
        FileAssetScope scope,
        CancellationToken cancellationToken);

    Task<FileAsset?> GetAsync(
        string fileId,
        FileAssetScope scope,
        CancellationToken cancellationToken);

    /// <summary>
    /// 获取当前会话已引用且可用的文件元数据，不读取对象存储内容。
    /// </summary>
    Task<FileAsset?> GetReferencedAsync(
        string fileId,
        FileAssetScope scope,
        CancellationToken cancellationToken);

    /// <summary>
    /// 列出当前会话引用的文件资产。只返回当前租户和用户拥有的资产。
    /// </summary>
    Task<IReadOnlyList<FileAsset>> ListAsync(
        FileAssetScope scope,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<FileAsset>> ListRecentOutputsAsync(FileAssetScope scope, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// 在当前请求范围内幂等地建立会话对文件的引用，供后续读取校验。只关联属于该租户和用户的文件。
    /// </summary>
    Task EnsureReferencesAsync(
        IReadOnlyList<string> fileIds,
        FileAssetScope scope,
        CancellationToken cancellationToken);

    Task<FileAssetContent> ReadAsync(
        string fileId,
        FileAssetScope scope,
        CancellationToken cancellationToken,
        long? maxBytes = null);

    /// <summary>校验会话引用、资产所有权和就绪状态，返回有大小上限的下载。</summary>
    Task<FileDownload> PrepareDownloadAsync(string fileId, FileAssetScope scope, CancellationToken cancellationToken);

    /// <summary>只允许当前租户分区内的对象，读取量不能超过配置与调用方指定的上限。</summary>
    Task CopyObjectToAsync(
        string objectKey,
        FileAssetScope scope,
        Stream destination,
        CancellationToken cancellationToken,
        long? maxBytes = null);

    /// <summary>Read at most the requested prefix for an authorized preview.</summary>
    Task<byte[]> ReadPreviewAsync(string objectKey, FileAssetScope scope, int limit, CancellationToken ct)
        => ReadObjectAsync(objectKey, scope, ct, limit);

    Task CopyReferencedToAsync(string fileId, FileAssetScope scope, Stream destination, long maxBytes, CancellationToken cancellationToken);

    Task<string> ReadTextAsync(
        string fileId,
        FileAssetScope scope,
        CancellationToken cancellationToken);

    /// <summary>
    /// 按对象存储键直读对象内容。键必须位于当前租户分区内，防止跨租户读取。
    /// 供模型工具读取 MCP 等外部组件直接写入对象存储的文件。
    /// </summary>
    Task<byte[]> ReadObjectAsync(
        string objectKey,
        FileAssetScope scope,
        CancellationToken cancellationToken,
        long? maxBytes = null);

    /// <summary>
    /// 按对象存储键直读 UTF-8 文本内容。与 <see cref="ReadTextAsync"/> 共享函数读取限额，
    /// 键必须位于当前租户分区内，防止跨租户读取。
    /// </summary>
    Task<string> ReadObjectTextAsync(
        string objectKey,
        FileAssetScope scope,
        CancellationToken cancellationToken);

}
