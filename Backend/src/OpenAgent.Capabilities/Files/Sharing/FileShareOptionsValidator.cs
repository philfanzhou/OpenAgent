using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Files;

namespace OpenAgent.Capabilities.Files.Sharing;

internal sealed class FileShareOptionsValidator : IValidateOptions<FileShareOptions>
{
    public ValidateOptionsResult Validate(string? name, FileShareOptions options)
    {
        List<string> failures = [];
        if (options.TemporaryLifetimeSeconds <= 0)
        {
            failures.Add("FileAssets:Share:TemporaryLifetimeSeconds must be greater than zero.");
        }
        if (options.SingleUseLifetimeSeconds <= 0)
        {
            failures.Add("FileAssets:Share:SingleUseLifetimeSeconds must be greater than zero.");
        }
        if (options.LongTermLifetimeSeconds <= 0)
        {
            failures.Add("FileAssets:Share:LongTermLifetimeSeconds must be greater than zero.");
        }
        if (options.MaxLifetimeSeconds <= 0)
        {
            failures.Add("FileAssets:Share:MaxLifetimeSeconds must be greater than zero.");
        }
        else if (options.MaxLifetimeSeconds > FileShareOptions.MaxLifetimeLimitSeconds)
        {
            // 硬上限 365 天：配置也不能放开，杜绝永久有效的分享链接。
            failures.Add($"FileAssets:Share:MaxLifetimeSeconds cannot exceed {FileShareOptions.MaxLifetimeLimitSeconds} seconds (365 days).");
        }
        ValidateAudienceAndBaseUrl(options, failures);

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }

    /// <summary>Audience-scoped lifetime and download limits, plus the public base URL scheme.</summary>
    private static void ValidateAudienceAndBaseUrl(FileShareOptions options, List<string> failures)
    {
        if (options.UserAudienceLifetimeSeconds <= 0 || options.UserAudienceLifetimeSeconds > options.MaxLifetimeSeconds)
        {
            failures.Add("FileAssets:Share:UserAudienceLifetimeSeconds must be within (0, MaxLifetimeSeconds].");
        }
        if (options.McpAudienceLifetimeSeconds <= 0 || options.McpAudienceLifetimeSeconds > options.MaxLifetimeSeconds)
        {
            failures.Add("FileAssets:Share:McpAudienceLifetimeSeconds must be within (0, MaxLifetimeSeconds].");
        }
        if (options.McpAudienceMaxDownloads < 1)
        {
            failures.Add("FileAssets:Share:McpAudienceMaxDownloads must be at least 1.");
        }
        if (Uri.TryCreate(options.PublicBaseUrl, UriKind.Absolute, out Uri? uri)
            && uri.Scheme != Uri.UriSchemeHttp
            && uri.Scheme != Uri.UriSchemeHttps)
        {
            failures.Add("FileAssets:Share:PublicBaseUrl must use http(s).");
        }
    }
}
