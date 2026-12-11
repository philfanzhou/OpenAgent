using System.Text.Json;
using System.Text.Json.Serialization;
using OpenAgent.Contracts.Files;

namespace OpenAgent.Application.Observability;

/// <summary>
/// 一个待进审计面的会话附件：元数据 + 可选的 base64 内容。
/// </summary>
/// <remarks>
/// 引擎把它作为 <c>openagent.attachment.N</c> 标签随 trace 发给审计网关；
/// 网关用审计公钥加密转存对象存储、在会话输入里留下 ⟦MEDIA#…⟧ 标记，
/// 并<b>删除</b> base64 标签——附件字节永远不进 Langfuse。
/// 文件名会经过网关的 PII 脱敏，与对话文本同一套规则。
/// </remarks>
public sealed record AuditAttachment
{
    /// <summary>超出该大小的附件不发布内容（dataB64 = null），审计台只显示元数据。</summary>
    public const long MaxPublishedBytes = 4 * 1024 * 1024;

    /// <summary>单轮最多发布的附件数，超出部分同样只保留元数据。</summary>
    public const int MaxPublishedCount = 8;

    /// <summary>全部附件的发布内容总预算（base64 后约 13 MB，网关请求体上限 16 MB）。</summary>
    public const long MaxPublishedTotalBytes = 10 * 1024 * 1024;

    public required string FileId { get; init; }

    public required string FileName { get; init; }

    public required string MediaType { get; init; }

    /// <summary>文件真实大小（字节）；与 dataB64 解码长度必须一致，网关据此校验。</summary>
    public required long Bytes { get; init; }

    /// <summary>附件内容（base64）。null = 内容未入审计（超限/读取失败），仅元数据。</summary>
    public string? DataB64 { get; init; }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    // 字段名与审计网关（Python）解析侧一一对应：camelCase；null 字段省略。
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

/// <summary>
/// 从平台文件服务读取当轮附件，组装成 <see cref="AuditAttachment"/> 列表。
/// 尽力而为：任何一步失败都退化为"仅元数据"，绝不让审计发布影响对话本身。
/// </summary>
public static class AuditAttachmentBuilder
{
    /// <param name="files">平台文件服务；null（未注册/禁用）时全部退化为仅元数据。</param>
    public static async Task<IReadOnlyList<AuditAttachment>> BuildAsync(
        IFileAssetService? files,
        IReadOnlyList<string> fileIds,
        FileAssetScope scope,
        CancellationToken cancellationToken)
    {
        if (fileIds.Count == 0)
        {
            return Array.Empty<AuditAttachment>();
        }

        List<AuditAttachment> attachments = [];
        long budget = AuditAttachment.MaxPublishedTotalBytes;
        foreach (string fileId in fileIds.Distinct(StringComparer.Ordinal))
        {
            if (attachments.Count >= AuditAttachment.MaxPublishedCount)
            {
                break;
            }

            FileAsset? asset;
            try
            {
                asset = files is null
                    ? null
                    : await files.GetReferencedAsync(fileId, scope, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // 文件服务禁用/异常：元数据也拿不到，跳过该附件。
                continue;
            }

            if (asset is null)
            {
                continue;
            }

            byte[]? data = null;
            if (files is not null
                && asset.Length <= AuditAttachment.MaxPublishedBytes
                && asset.Length <= budget)
            {
                try
                {
                    FileAssetContent content = await files.ReadAsync(
                        fileId, scope, cancellationToken, AuditAttachment.MaxPublishedBytes).ConfigureAwait(false);
                    // 长度不一致（截断、写入中）按无内容处理：网关会拒绝
                    // bytes 与实际不符的附件并丢弃整批，这里必须先挡住。
                    if (content.Data.LongLength == asset.Length)
                    {
                        data = content.Data;
                        budget -= asset.Length;
                    }
                }
                catch
                {
                    // 读取失败：退化为仅元数据。
                }
            }

            attachments.Add(new AuditAttachment
            {
                FileId = asset.FileId,
                FileName = asset.FileName,
                MediaType = asset.MediaType,
                Bytes = asset.Length,
                DataB64 = data is null ? null : Convert.ToBase64String(data)
            });
        }

        return attachments;
    }
}
