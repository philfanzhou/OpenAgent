using System.Diagnostics.CodeAnalysis;

namespace OpenAgent.Contracts.Configuration;

public static class OpenAIImagesEndpoint
{
    public const string GenerationsPath = "/images/generations";

    /// <summary>允许模型服务基地址或完整生成地址，探测和调用使用同一前缀。</summary>
    public static bool TryGetBaseUrl(string? endpoint, [NotNullWhen(true)] out string? baseUrl)
    {
        baseUrl = null;
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri)
            || !uri.IsWellFormedOriginalString()
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length != 0
            || uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            return false;
        }

        string path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith(GenerationsPath, StringComparison.Ordinal))
            path = path[..^GenerationsPath.Length].TrimEnd('/');
        baseUrl = uri.GetLeftPart(UriPartial.Authority) + path;
        return true;
    }
}
