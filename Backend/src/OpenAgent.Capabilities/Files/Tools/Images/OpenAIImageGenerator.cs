using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace OpenAgent.Capabilities.Files.Tools.Images;

internal sealed class OpenAIImageGenerator(HttpClient client, IOptions<ImageGenerationOptions> options)
{
    internal async Task<byte[]> GenerateAsync(string prompt, string size, CancellationToken ct)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, "https://api.openai.com/v1/images/generations");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Value.ApiKey);
        request.Content = JsonContent.Create(new { model = options.Value.Model, prompt, size, n = 1, output_format = "png" });
        using HttpResponseMessage response = await client.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using JsonDocument json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false));
        JsonElement root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out JsonElement data)
            || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() != 1
            || data[0].ValueKind != JsonValueKind.Object || !data[0].TryGetProperty("b64_json", out JsonElement encoded)
            || encoded.ValueKind != JsonValueKind.String || !encoded.TryGetBytesFromBase64(out byte[]? bytes)
            || bytes.Length == 0)
        {
            throw new InvalidDataException();
        }

        using SKData raw = SKData.CreateCopy(bytes);
        using SKCodec? codec = SKCodec.Create(raw);
        if (codec?.EncodedFormat != SKEncodedImageFormat.Png || $"{codec.Info.Width}x{codec.Info.Height}" != size)
        {
            throw new InvalidDataException();
        }
        return bytes;
    }
}
