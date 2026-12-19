using System.Text.Json;
using Microsoft.Extensions.Options;
using OpenAgent.Capabilities.Files.Requests;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Capabilities.Files.Tools.Images;

internal sealed class ImageGenerationCapabilitySource(
    IOptions<ImageGenerationOptions> options,
    IOptions<FileAssetOptions> assets,
    FileAssetExecutionContext context,
    OpenAIImageGenerator generator,
    IFileAssetService files) : ICapabilitySource
{
    public Task<IReadOnlyList<CapabilityDefinition>> DiscoverAsync(
        string agentId, AgentConfig config, IAgentUserContext user, CancellationToken cancellationToken)
    {
        ImageGenerationOptions settings = options.Value;
        FileAssetScope? scope = context.Scope;
        if (!settings.Enabled || !assets.Value.Enabled || string.IsNullOrWhiteSpace(scope?.ConversationId)
            || settings.TenantId != scope.TenantId || settings.AgentId != agentId)
        {
            return Task.FromResult<IReadOnlyList<CapabilityDefinition>>([]);
        }

        return Task.FromResult<IReadOnlyList<CapabilityDefinition>>([
            new("generate_image",
                "Generate one PNG from text with OpenAI after approval. This may incur charges. "
                + "Call publish_files with the returned fileId to deliver it. Do not automatically retry.",
                """{"type":"object","properties":{"prompt":{"type":"string","minLength":1,"maxLength":4000},"size":{"type":"string","enum":["1024x1024","1536x1024","1024x1536"]}},"required":["prompt"],"additionalProperties":false}""",
                AgentResourceType.Tool, "image-generation", (args, ct) => GenerateAsync(args, scope, ct),
                Approval: new ToolApprovalPolicy
                {
                    Action = "将提示词发送至 OpenAI 生成一张图片（可能收费）",
                    BuildPreview = args => JsonSerializer.Serialize(new { settings.Model, arguments = args })
                })
        ]);
    }

    private async Task<ToolResult> GenerateAsync(
        IReadOnlyDictionary<string, object?> args, FileAssetScope scope, CancellationToken ct)
    {
        string? prompt = args.GetValueOrDefault("prompt")?.ToString();
        string size = args.GetValueOrDefault("size")?.ToString() ?? "1024x1024";
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > 4000
            || size is not ("1024x1024" or "1536x1024" or "1024x1536"))
        {
            return ToolResult.Error("Provide a prompt up to 4000 characters and a supported size.", "invalid_arguments");
        }

        try
        {
            byte[] bytes = await generator.GenerateAsync(prompt, size, ct).ConfigureAwait(false);
            using MemoryStream content = new(bytes, writable: false);
            FileAsset asset = await files.UploadAsync(new FileAssetCreateRequest
            {
                FileName = $"image-{Guid.NewGuid():N}.png",
                MediaType = "image/png",
                Source = FileAssetSource.Agent
            }, content, scope, ct).ConfigureAwait(false);
            await files.EnsureReferencesAsync([asset.FileId], scope, ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(new
            {
                fileId = asset.FileId, fileName = asset.FileName, mediaType = asset.MediaType,
                notice = "Call publish_files to attach this image."
            });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ToolResult.Error("Generation timed out. Do not retry automatically.", "image_timeout", timedOut: true);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or JsonException or AgentException)
        {
            return ToolResult.Error("Generation or storage failed. Do not retry automatically.", "image_generation_failed");
        }
    }
}
