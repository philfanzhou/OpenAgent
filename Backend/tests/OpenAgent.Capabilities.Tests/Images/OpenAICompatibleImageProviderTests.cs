using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using OpenAgent.Capabilities.Files.Services;
using OpenAgent.Capabilities.Files.Tools.Images;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Security;
using Xunit;

namespace OpenAgent.Capabilities.Tests.Images;

public sealed class OpenAICompatibleImageProviderTests
{
    [Theory]
    [InlineData("https://gateway.example/proxy/v1", "secret")]
    [InlineData("https://gateway.example/proxy/v1/", "")]
    [InlineData("https://gateway.example/proxy/v1/images/generations/", "secret")]
    public async Task GenerateAsync_Base64Response_UsesProfileAndMinimalPayload(string endpoint, string apiKey)
    {
        using var client = new HttpClient(new Handler(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://gateway.example/proxy/v1/images/generations", request.RequestUri?.AbsoluteUri);
            Assert.Equal(apiKey.Length == 0 ? null : "Bearer secret", request.Headers.Authorization?.ToString());
            JsonElement body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal(4, body.EnumerateObject().Count());
            Assert.Equal("third-party/model", body.GetProperty("model").GetString());
            Assert.Equal("coffee", body.GetProperty("prompt").GetString());
            Assert.Equal("768x1024", body.GetProperty("size").GetString());
            Assert.Equal(1, body.GetProperty("n").GetInt32());
            return new() { Content = JsonContent.Create(new { data = new[] { new { b64_json = "AQID" } } }) };
        }));

        byte[] result = await Create(client).GenerateAsync(Profile(endpoint, apiKey), "coffee", "768x1024", default);

        Assert.Equal(new byte[] { 1, 2, 3 }, result);
        Assert.Null(client.DefaultRequestHeaders.Authorization);
    }

    [Theory]
    [InlineData("https://user:pass@gateway.example/v1", "key")]
    [InlineData("https://gateway.example/v1?query=1", "key")]
    [InlineData("https://gateway.example/v1#ignored", "key")]
    [InlineData("file:///tmp/a", "key")]
    [InlineData("https://gateway.example/v1", "***")]
    [InlineData("https://gateway.example/v1", "bad\r\nkey")]
    public async Task GenerateAsync_InvalidProfile_DoesNotSendRequest(string endpoint, string apiKey)
    {
        using var client = new HttpClient(new Handler((_, _) => throw new InvalidOperationException()));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Create(client).GenerateAsync(Profile(endpoint, apiKey), "coffee", "1024x1024", default));
    }

    [Fact]
    public async Task GenerateAsync_SignedUrl_DownloadsWithoutModelCredential()
    {
        const string url = "https://cdn.example/output.png?sig=one%2Btwo";
        using var client = Respond("""{"data":[{"b64_json":null,"url":"https://cdn.example/output.png?sig=one%2Btwo"}]}""");
        using var download = new HttpClient(new Handler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(url, request.RequestUri?.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            return Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent([1, 2, 3]) });
        }));

        byte[] result = await Create(client, download).GenerateAsync(Profile(), "coffee", "1024x1024", default);

        Assert.Equal(new byte[] { 1, 2, 3 }, result);
    }

    [Theory]
    [InlineData("http://127.0.0.1/path")]
    [InlineData("http://[::1]/path")]
    [InlineData("http://169.254.169.254/path")]
    [InlineData("https://user:pass@cdn.example/path")]
    [InlineData("file:///tmp/output.png")]
    public async Task GenerateAsync_UnsafeResultUrl_RejectsBeforeDownload(string url)
    {
        using var client = Respond(JsonSerializer.Serialize(new { data = new[] { new { url } } }));
        await Assert.ThrowsAsync<AgentException>(() =>
            Create(client).GenerateAsync(Profile(), "coffee", "1024x1024", default));
    }

    [Fact]
    public async Task GenerateAsync_DownloadRedirectToPrivateAddress_RejectsSecondRequest()
    {
        using var client = Respond(UrlResponse);
        using var download = new HttpClient(new Handler((request, _) =>
        {
            Assert.Equal("cdn.example", request.RequestUri?.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect)
            {
                Headers = { Location = new Uri("http://10.0.0.1/private") }
            });
        }));
        await Assert.ThrowsAsync<AgentException>(() =>
            Create(client, download).GenerateAsync(Profile(), "coffee", "1024x1024", default));
    }

    [Fact]
    public async Task ConnectPublicAsync_LocalHostname_RejectsLoopbackResolution()
    {
        AgentException error = await Assert.ThrowsAsync<AgentException>(() =>
            FileAssetUrlDownloader.ConnectPublicAsync("localhost", 80, default).AsTask());
        Assert.Contains("内网", error.Message);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"data":[]}""")]
    [InlineData("""{"data":[{},{}]}""")]
    [InlineData("""{"data":[{"b64_json":"not-a-base64!"}]}""")]
    [InlineData("""{"data":[{"url":""}]}""")]
    public async Task GenerateAsync_UnusableResponse_RejectsPayload(string response)
    {
        using var client = Respond(response);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Create(client).GenerateAsync(Profile(), "coffee", "1024x1024", default));
    }

    [Theory]
    [InlineData(HttpStatusCode.Redirect)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task GenerateAsync_GenerationError_NoRetryOrDownload(HttpStatusCode status)
    {
        int calls = 0;
        using var client = new HttpClient(new Handler((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Headers = { Location = new Uri("https://cdn.example/image") },
                Content = new StringContent("internal detail")
            });
        }));
        HttpRequestException error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            Create(client).GenerateAsync(Profile(), "coffee", "1024x1024", default));
        Assert.Equal(1, calls);
        Assert.DoesNotContain("internal detail", error.Message);
    }

    [Fact]
    public async Task GenerateAsync_OverFileLimit_RejectsBase64AndDownload()
    {
        using var inline = Respond("""{"data":[{"b64_json":"AQID"}]}""");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Create(inline, maxBytes: 2).GenerateAsync(Profile(), "coffee", "1024x1024", default));

        using var client = Respond(UrlResponse);
        using var download = Respond("abc");
        await Assert.ThrowsAsync<AgentException>(() =>
            Create(client, download, maxBytes: 2).GenerateAsync(Profile(), "coffee", "1024x1024", default));
    }

    [Fact]
    public async Task GenerateAsync_HighFileLimit_EnforcesProviderDownloadLimit()
    {
        using var client = Respond(UrlResponse);
        using var download = new HttpClient(new Handler((_, _) =>
            Task.FromResult(new HttpResponseMessage
            {
                Content = new ByteArrayContent([1]) { Headers = { ContentLength = 24 * 1024 * 1024 + 1 } }
            })));
        await Assert.ThrowsAsync<AgentException>(() =>
            Create(client, download, maxBytes: 100 * 1024 * 1024).GenerateAsync(Profile(), "coffee", "1024x1024", default));
    }

    [Fact]
    public async Task GenerateAsync_CancelDuringDownload_PropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        using var client = Respond(UrlResponse);
        using var download = new HttpClient(new Handler((_, ct) =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException();
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Create(client, download).GenerateAsync(Profile(), "coffee", "1024x1024", cts.Token));
    }

    private const string UrlResponse = """{"data":[{"url":"https://cdn.example/output.png"}]}""";

    private static LlmProviderProfile Profile(string endpoint = "https://gateway.example/v1", string key = "secret") =>
        new() { Format = ApiFormat.OpenAIImages, Endpoint = endpoint, ApiKey = key, ModelId = "third-party/model" };

    private static HttpClient Respond(string body) => new(new Handler((_, _) =>
        Task.FromResult(new HttpResponseMessage { Content = new StringContent(body) })));

    private static OpenAICompatibleImageProvider Create(HttpClient client, HttpClient? download = null, long maxBytes = 1024)
    {
        var assets = Options.Create(new FileAssetOptions { MaxFileSizeBytes = maxBytes });
        var downloader = new FileAssetUrlDownloader(new DownloadFactory(download), assets,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));
        return new(client, downloader, assets);
    }

    private sealed class DownloadFactory(HttpClient? download) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal("AgentFileDownload", name);
            return download ?? throw new InvalidOperationException("Unexpected download.");
        }
    }

    private sealed class Handler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            send(request, ct);
    }
}
