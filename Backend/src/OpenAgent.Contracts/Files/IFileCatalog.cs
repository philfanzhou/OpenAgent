namespace OpenAgent.Contracts.Files;

/// <summary>本人文件中心的元数据投影。列表不返回存储位置、下载令牌和文件内容。</summary>
public interface IFileCatalog
{
    Task<FileCatalogPage> ListAsync(FileAssetScope scope, string source, string keyword, int skip, int take,
        CancellationToken cancellationToken);

    Task<bool> OwnsConversationAsync(FileAssetScope scope, CancellationToken cancellationToken);
}

public sealed record FileCatalogPage(IReadOnlyList<FileCatalogItem> Items, int? NextSkip);

public sealed record FileCatalogItem(
    string FileId, string FileName, string MediaType, long Length, DateTimeOffset CreatedAt,
    string Source, string? ConversationId = null, string? MessageId = null,
    string? ShareId = null, DateTimeOffset? ExpiresAt = null, string? Status = null);
