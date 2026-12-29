using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Capabilities.Files.Sharing;

internal sealed class FileShareService(
    IFileAssetService files,
    IFileShareRepository shares,
    IFileObjectStore objectStore,
    IOptions<FileAssetOptions> fileOptions,
    IOptions<FileShareOptions> options) : IFileShareService
{
    public async Task<FileShareLink> CreateAsync(
        string fileId,
        FileAssetScope scope,
        FileShareRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(fileId))
        {
            throw new AgentException(AgentErrorCode.InvalidRequest, "FileId is required.");
        }

        FileAsset? asset = await files.GetAsync(fileId, scope, cancellationToken).ConfigureAwait(false);
        if (asset == null)
        {
            throw new AgentException(AgentErrorCode.NotFound, $"File '{fileId}' was not found.");
        }
        if (asset.State != FileAssetState.Ready)
        {
            throw new AgentException(AgentErrorCode.DependencyUnavailable, $"File '{fileId}' is not ready.");
        }
        FileObjectTenantScope.EnsureTenantPartition(asset.ObjectKey, scope.TenantId);

        (DateTimeOffset expiresAt, int? maxDownloads, FileShareMode mode) = ResolvePolicy(request);
        string token = FileShareTokens.NewToken();
        DateTimeOffset createdAt = DateTimeOffset.UtcNow;
        string shareIdHash = FileShareTokens.Hash(token);
        await shares.CreateAsync(
            new FileShareLinkRecord
            {
                ShareIdHash = shareIdHash,
                FileId = asset.FileId,
                TenantId = asset.TenantId,
                OwnerUserId = asset.OwnerUserId,
                ObjectKey = asset.ObjectKey,
                FileName = asset.FileName,
                MediaType = asset.MediaType,
                Length = asset.Length,
                Mode = mode,
                ExpiresAt = expiresAt,
                MaxDownloads = maxDownloads,
                DownloadCount = 0,
                CreatedAt = createdAt
            },
            cancellationToken).ConfigureAwait(false);

        return new FileShareLink
        {
            ShareId = shareIdHash,
            FileId = asset.FileId,
            FileName = asset.FileName,
            MediaType = asset.MediaType,
            Length = asset.Length,
            Mode = mode,
            Url = BuildUrl(token),
            ExpiresAt = expiresAt,
            MaxDownloads = maxDownloads,
            DownloadCount = 0,
            CreatedAt = createdAt
        };
    }

    public async Task<FileDownload?> RedeemAsync(
        string token,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        FileShareLinkRecord? record = await shares.GetAsync(
            FileShareTokens.Hash(token),
            cancellationToken).ConfigureAwait(false);
        if (record == null || record.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            return null;
        }

        // 先核销再读取：保证“单次下载”在并发和读取失败时都不会被二次使用。
        if (!await shares.TryRedeemAsync(record.ShareIdHash, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        FileObjectTenantScope.EnsureTenantPartition(record.ObjectKey, record.TenantId);
        long maxBytes = Math.Min(record.Length, fileOptions.Value.MaxFileSizeBytes);
        return new FileDownload(record.FileName, record.MediaType, record.Length, async (destination, ct) =>
        {
            try
            {
                await objectStore.CopyToAsync(record.ObjectKey, destination, maxBytes, ct).ConfigureAwait(false);
            }
            catch (AgentException ex) when (ex.ErrorCode == AgentErrorCode.InvalidRequest)
            {
                // S3 的超限消息包含对象键，不得返回给匿名接收方。
                throw new AgentException(ex.ErrorCode, "Shared file exceeds the download limit.", innerException: ex);
            }
        });
    }

    public async Task<IReadOnlyList<FileShareSummary>> ListAsync(
        FileAssetScope scope,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<FileShareLinkRecord> records = await shares.ListByOwnerAsync(
            scope.TenantId,
            scope.UserId,
            cancellationToken).ConfigureAwait(false);
        return records
            .Select(ToSummary)
            .ToList();
    }

    public Task<bool> RevokeAsync(
        string shareIdHash,
        FileAssetScope scope,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(shareIdHash))
        {
            return Task.FromResult(false);
        }

        return shares.TryRevokeAsync(shareIdHash, scope.TenantId, scope.UserId, cancellationToken);
    }

    private static FileShareSummary ToSummary(FileShareLinkRecord record) => new()
    {
        ShareId = record.ShareIdHash,
        FileId = record.FileId,
        FileName = record.FileName,
        MediaType = record.MediaType,
        Length = record.Length,
        Mode = record.Mode,
        ExpiresAt = record.ExpiresAt,
        MaxDownloads = record.MaxDownloads,
        DownloadCount = record.DownloadCount,
        CreatedAt = record.CreatedAt
    };

    /// <summary>
    /// 解析最终策略：显式 mode 优先（含其默认时长与下载限制）；未指定 mode 时按
    /// audience 默认策略（MCP：短有效期限次；User：较长有效期不限次）生成 Custom 分享。
    /// expiresInSeconds 在两种来源下都覆盖默认时长。
    /// </summary>
    private (DateTimeOffset ExpiresAt, int? MaxDownloads, FileShareMode Mode) ResolvePolicy(
        FileShareRequest request)
    {
        FileShareOptions settings = options.Value;
        int lifetimeSeconds;
        int? maxDownloads;
        FileShareMode mode;
        if (request.Mode is { } explicitMode)
        {
            mode = explicitMode;
            (lifetimeSeconds, maxDownloads) = explicitMode switch
            {
                FileShareMode.SingleUse => (settings.SingleUseLifetimeSeconds, (int?)1),
                FileShareMode.LongTerm => (settings.LongTermLifetimeSeconds, null),
                _ => (settings.TemporaryLifetimeSeconds, null)
            };
        }
        else if (request.Audience == FileShareAudience.Mcp)
        {
            mode = FileShareMode.Custom;
            lifetimeSeconds = settings.McpAudienceLifetimeSeconds;
            maxDownloads = settings.McpAudienceMaxDownloads;
        }
        else
        {
            mode = FileShareMode.Custom;
            lifetimeSeconds = settings.UserAudienceLifetimeSeconds;
            maxDownloads = null;
        }

        if (request.ExpiresInSeconds is not null)
        {
            if (request.ExpiresInSeconds.Value <= 0)
            {
                throw new AgentException(
                    AgentErrorCode.InvalidRequest,
                    "ExpiresInSeconds must be greater than zero; permanent shares are not supported.");
            }

            if (request.ExpiresInSeconds.Value > settings.MaxLifetimeSeconds)
            {
                throw new AgentException(
                    AgentErrorCode.InvalidRequest,
                    $"Share lifetime cannot exceed {settings.MaxLifetimeSeconds} seconds.");
            }

            lifetimeSeconds = request.ExpiresInSeconds.Value;
        }

        return (DateTimeOffset.UtcNow.AddSeconds(lifetimeSeconds), maxDownloads, mode);
    }

    private string BuildUrl(string token)
    {
        string path = $"{IFileShareService.RoutePrefix}/{token}";
        string? baseUrl = options.Value.PublicBaseUrl?.TrimEnd('/');
        return string.IsNullOrWhiteSpace(baseUrl) ? path : $"{baseUrl}{path}";
    }
}
