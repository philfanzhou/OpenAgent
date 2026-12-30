using OpenAgent.Contracts.Configuration;

namespace OpenAgent.Capabilities.Files.Tools.Images;

/// <summary>每种协议独立处理请求、鉴权和结果获取。返回图片原始字节，由工具统一校验及交付。</summary>
internal interface IImageGenerationProvider
{
    ApiFormat Format { get; }

    bool IsValidEndpoint(string endpoint);

    Task<byte[]> GenerateAsync(LlmProviderProfile profile, string prompt, string size, CancellationToken ct);
}
