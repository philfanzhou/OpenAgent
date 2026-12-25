using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Capabilities.Files.Services;

/// <summary>
/// Downloads an explicitly supplied public HTTP(S) resource with bounded redirects and content size.
/// </summary>
internal sealed class FileAssetUrlDownloader
{
    internal const int DefaultTimeoutSeconds = 30;
    private const int MaxRedirects = 3;
    private const string GenericMediaType = "application/octet-stream";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly FileAssetOptions _options;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolveHostAddresses;

    public FileAssetUrlDownloader(
        IHttpClientFactory httpClientFactory,
        IOptions<FileAssetOptions> options)
        : this(httpClientFactory, options, ResolveHostAddressesAsync)
    {
    }

    internal FileAssetUrlDownloader(
        IHttpClientFactory httpClientFactory,
        IOptions<FileAssetOptions> options,
        Func<string, CancellationToken, Task<IPAddress[]>> resolveHostAddresses)
    {
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
        _resolveHostAddresses = resolveHostAddresses;
    }

    internal Task<DownloadedFile> DownloadAsync(
        string address,
        CancellationToken cancellationToken) =>
        DownloadAsync(address, _options.MaxFileSizeBytes, cancellationToken);

    internal async Task<DownloadedFile> DownloadAsync(
        string address,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        maxBytes = Math.Min(maxBytes, _options.MaxFileSizeBytes);
        Uri current = await ValidateAddressAsync(address, cancellationToken).ConfigureAwait(false);
        HttpClient client = _httpClientFactory.CreateClient("AgentFileDownload");

        for (int redirect = 0; ; redirect++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            using HttpResponseMessage response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);

            if (IsRedirect(response.StatusCode))
            {
                if (redirect >= MaxRedirects)
                {
                    throw new AgentException(
                        AgentErrorCode.InvalidRequest,
                        "下载地址的重定向次数超过限制。");
                }

                Uri? location = response.Headers.Location;
                if (location == null)
                {
                    throw new AgentException(
                        AgentErrorCode.InvalidRequest,
                        "下载地址返回了无效的重定向响应。");
                }

                current = await ValidateAddressAsync(
                    new Uri(current, location).ToString(),
                    cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new AgentException(
                    AgentErrorCode.DependencyUnavailable,
                    $"下载地址返回 HTTP {(int)response.StatusCode}。");
            }

            if (response.Content.Headers.ContentLength is > 0
                && response.Content.Headers.ContentLength > maxBytes)
            {
                throw new AgentException(
                    AgentErrorCode.InvalidRequest,
                    "远程文件超过当前会话的文件大小限制。");
            }

            string fileName = ResolveFileName(response, current);
            string mediaType = ResolveMediaType(response.Content.Headers.ContentType?.MediaType, fileName);
            byte[] content = await ReadBoundedAsync(response.Content, maxBytes, cancellationToken).ConfigureAwait(false);
            return new DownloadedFile(fileName, mediaType, content);
        }
    }

    private async Task<Uri> ValidateAddressAsync(
        string address,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new AgentException(
                AgentErrorCode.InvalidRequest,
                "只支持不带账号密码的 HTTP(S) 下载地址。");
        }

        await ResolvePublicAddressesAsync(uri.DnsSafeHost, _resolveHostAddresses, cancellationToken).ConfigureAwait(false);
        return uri;
    }

    private static async Task<IPAddress[]> ResolvePublicAddressesAsync(
        string host,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        CancellationToken cancellationToken)
    {
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out IPAddress? literal))
        {
            addresses = [literal];
        }
        else
        {
            try
            {
                addresses = await resolve(host, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is SocketException or ArgumentException)
            {
                throw new AgentException(
                    AgentErrorCode.InvalidRequest,
                    "下载地址的主机无法解析。",
                    innerException: exception);
            }
        }

        if (addresses.Length == 0)
        {
            throw new AgentException(AgentErrorCode.InvalidRequest, "下载地址的主机无法解析。");
        }

        foreach (IPAddress address in addresses)
        {
            EnsureAddressAllowed(address);
        }
        return addresses;
    }

    private static Task<IPAddress[]> ResolveHostAddressesAsync(
        string host,
        CancellationToken cancellationToken) =>
        Dns.GetHostAddressesAsync(host, cancellationToken);

    private static async Task<byte[]> ReadBoundedAsync(
        HttpContent content,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        await using Stream input = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var output = new MemoryStream();
        byte[] buffer = new byte[81920];
        while (true)
        {
            int read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (output.Length > maxBytes - read)
            {
                throw new AgentException(
                    AgentErrorCode.InvalidRequest,
                    "远程文件超过当前会话的文件大小限制。");
            }

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        if (output.Length == 0)
        {
            throw new AgentException(AgentErrorCode.InvalidRequest, "远程文件内容为空。");
        }

        return output.ToArray();
    }

    private static string ResolveFileName(HttpResponseMessage response, Uri address)
    {
        ContentDispositionHeaderValue? disposition = response.Content.Headers.ContentDisposition;
        string? candidate = disposition?.FileNameStar ?? disposition?.FileName;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = Uri.UnescapeDataString(address.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() ?? string.Empty);
        }

        candidate = Path.GetFileName(candidate.Trim().Trim('"').Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(candidate) || candidate is "." or "..")
        {
            candidate = "download";
        }

        string mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
        if (string.IsNullOrWhiteSpace(Path.GetExtension(candidate))
            && FileMediaTypeCatalog.TryGetExtensionForMediaType(mediaType, out string extension))
        {
            candidate += extension;
        }

        return candidate;
    }

    private static string ResolveMediaType(string? mediaType, string fileName)
    {
        if (!string.IsNullOrWhiteSpace(mediaType)
            && !mediaType.Equals(GenericMediaType, StringComparison.OrdinalIgnoreCase))
        {
            return mediaType;
        }

        return FileMediaTypeCatalog.TryGetMediaType(Path.GetExtension(fileName), out string inferred)
            ? inferred
            : mediaType ?? GenericMediaType;
    }

    private static bool IsRedirect(HttpStatusCode statusCode) => statusCode is
        HttpStatusCode.MovedPermanently or
        HttpStatusCode.Found or
        HttpStatusCode.SeeOther or
        HttpStatusCode.TemporaryRedirect or
        HttpStatusCode.PermanentRedirect;

    /// <summary>连接时对最终目标 IP 再做一次拦截：校验阶段与 HttpClient 实际连接之间
    /// 存在 DNS 重新解析（TOCTOU/rebinding）窗口，只有连接级校验能真正闭合它。</summary>
    internal static void EnsureAddressAllowed(IPAddress address)
    {
        if (IsBlockedAddress(address))
        {
            throw new AgentException(
                AgentErrorCode.InvalidRequest,
                "出于安全原因，不允许下载内网或本机地址。");
        }
    }

    // 连接时重新校验 DNS 结果，并且只连接本次已校验的 IP，保留原主机名用于 TLS 和 Host。
    internal static async ValueTask<Stream> ConnectPublicAsync(string host, int port, CancellationToken cancellationToken)
    {
        IPAddress[] addresses = await ResolvePublicAddressesAsync(host, ResolveHostAddressesAsync, cancellationToken)
            .ConfigureAwait(false);
        Socket socket = new(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, port, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static bool IsBlockedAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address)
            || address.Equals(IPAddress.Any)
            || address.Equals(IPAddress.IPv6Any)
            || address.IsIPv6LinkLocal
            || address.IsIPv6SiteLocal
            || address.IsIPv6Multicast)
        {
            return true;
        }

        byte[] bytes = address.GetAddressBytes();
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return bytes[0] == 0
                || bytes[0] == 10
                || (bytes[0] == 100 && bytes[1] is >= 64 and <= 127)
                || (bytes[0] == 127)
                || (bytes[0] == 169 && bytes[1] == 254)
                || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
                || (bytes[0] == 192 && bytes[1] == 168)
                || bytes[0] >= 224;
        }

        return (bytes[0] & 0xFE) == 0xFC;
    }
}
