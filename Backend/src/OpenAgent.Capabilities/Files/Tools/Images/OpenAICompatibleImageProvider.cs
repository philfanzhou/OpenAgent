using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using OpenAgent.Capabilities.Files.Services;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Files;

namespace OpenAgent.Capabilities.Files.Tools.Images;

internal sealed class OpenAICompatibleImageProvider(
    HttpClient client,
    FileAssetUrlDownloader downloader,
    IOptions<FileAssetOptions> assets) : IImageGenerationProvider
{
    internal const int MaxResponseBytes = 24 * 1024 * 1024;

    public ApiFormat Format => ApiFormat.OpenAIImages;

    public bool IsValidEndpoint(string endpoint) => OpenAIImagesEndpoint.TryGetBaseUrl(endpoint, out _);

    public async Task<byte[]> GenerateAsync(LlmProviderProfile profile, string prompt, string size, CancellationToken ct)
    {
        if (profile.Format != Format || string.IsNullOrWhiteSpace(profile.ModelId)
            || !OpenAIImagesEndpoint.TryGetBaseUrl(profile.Endpoint, out string? baseUrl))
        {
            throw new InvalidDataException();
        }

        using HttpRequestMessage request = new(HttpMethod.Post, baseUrl + OpenAIImagesEndpoint.GenerationsPath);
        if (!string.IsNullOrEmpty(profile.ApiKey))
        {
            if (profile.ApiKey.StartsWith("***", StringComparison.Ordinal) || profile.ApiKey.Any(c => c < '!' || c > '~'))
            {
                throw new InvalidDataException();
            }
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", profile.ApiKey);
        }

        // 兼容网关对可选字段的支持不一。使用其默认格式，避免因格式不支持而二次发起计费请求。
        request.Content = JsonContent.Create(new { model = profile.ModelId, prompt, size, n = 1 });
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(client.Timeout);
        using HttpResponseMessage response = await client.SendAsync(request, budget.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        Stream body = await response.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
        using JsonDocument json = await JsonDocument.ParseAsync(body, cancellationToken: budget.Token).ConfigureAwait(false);
        JsonElement root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out JsonElement data)
            || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() != 1 || data[0].ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException();
        }

        JsonElement image = data[0];
        long maxBytes = Math.Min(assets.Value.MaxFileSizeBytes, MaxResponseBytes);
        if (image.TryGetProperty("b64_json", out JsonElement encoded) && encoded.ValueKind == JsonValueKind.String
            && !encoded.ValueEquals(""))
        {
            if (!encoded.TryGetBytesFromBase64(out byte[]? bytes) || bytes.Length == 0 || bytes.Length > maxBytes)
            {
                throw new InvalidDataException();
            }
            return bytes;
        }

        if (!image.TryGetProperty("url", out JsonElement url) || url.ValueKind != JsonValueKind.String
            || url.GetString() is not { Length: > 0 } address)
        {
            throw new InvalidDataException();
        }

        // 下载使用独立客户端，既不传递模型凭据，也不允许外部返回地址访问内网。
        using var download = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
        download.CancelAfter(TimeSpan.FromSeconds(FileAssetUrlDownloader.DefaultTimeoutSeconds));
        DownloadedFile file = await downloader.DownloadAsync(address, maxBytes, download.Token).ConfigureAwait(false);
        return file.Content;
    }
}
