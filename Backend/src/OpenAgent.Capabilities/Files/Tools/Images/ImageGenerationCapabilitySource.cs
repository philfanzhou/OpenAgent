using System.Text.Json;
using Microsoft.Extensions.Options;
using OpenAgent.Capabilities.Files.Requests;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Security;
using SkiaSharp;

namespace OpenAgent.Capabilities.Files.Tools.Images;

internal sealed class ImageGenerationCapabilitySource(
    IOptions<FileAssetOptions> assets,
    FileAssetExecutionContext context,
    ImageModelResolver models,
    IFileAssetService files) : ICapabilitySource
{
    private const int MaxPromptLength = 4000;

    public async Task<IReadOnlyList<CapabilityDefinition>> DiscoverAsync(
        string agentId, AgentConfig config, IAgentUserContext user, CancellationToken cancellationToken)
    {
        FileAssetScope? scope = context.Scope;
        if (!assets.Value.Enabled || string.IsNullOrWhiteSpace(scope?.ConversationId)
            || !user.IsAuthenticated || string.IsNullOrWhiteSpace(scope.TenantId) || string.IsNullOrWhiteSpace(scope.UserId)
            || user.TenantId != scope.TenantId || config.TenantId != scope.TenantId
            || user.UserId != scope.UserId || context.Turn?.AgentId != agentId) return [];

        var choices = await models.DiscoverAsync(agentId, config, user, cancellationToken).ConfigureAwait(false);
        if (choices.Count == 0) return [];

        return [
            new("generate_image",
                "Generate one image from text after human approval. This may incur charges. "
                + "Use publish_files with the returned fileId to deliver it. Do not automatically retry.",
                BuildSchema(choices), AgentResourceType.Tool, "image-generation",
                (args, ct) => GenerateAsync(agentId, user, scope, choices, args, ct),
                Approval: new ToolApprovalPolicy
                {
                    Action = "发送提示词并生成一张图片（可能收费）",
                    BuildPreview = args =>
                    {
                        var request = Parse(choices, args) ?? throw new ArgumentException("Invalid image arguments.");
                        return JsonSerializer.Serialize(new
                        {
                            provider = new Uri(request.Model.Endpoint).GetLeftPart(UriPartial.Authority),
                            profileId = request.Model.ProfileId, model = request.Model.ModelId,
                            size = request.Size, prompt = request.Prompt, count = 1, mayIncurCharges = true
                        });
                    }
                })
        ];
    }

    private static string BuildSchema(IReadOnlyList<ImageModelChoice> choices) => JsonSerializer.Serialize(new
    {
        type = "object",
        properties = new
        {
            prompt = new { type = "string", minLength = 1, maxLength = MaxPromptLength },
            profileId = new
            {
                type = "string", @enum = choices.Select(c => c.ProfileId), @default = choices[0].ProfileId
            },
            size = new
            {
                type = "string", @enum = choices.SelectMany(c => c.Sizes).Distinct(),
                description = "Supported sizes by profileId (first size is the default): "
                    + JsonSerializer.Serialize(choices.ToDictionary(c => c.ProfileId, c => c.Sizes))
            }
        },
        required = new[] { "prompt" },
        additionalProperties = false
    });

    private sealed record ImageRequest(ImageModelChoice Model, string Prompt, string Size);

    private static ImageRequest? Parse(IReadOnlyList<ImageModelChoice> choices, IReadOnlyDictionary<string, object?> args)
    {
        if (args.Keys.Any(k => k is not ("prompt" or "size" or "profileId"))) return null;
        string? prompt = ReadString(args.GetValueOrDefault("prompt"));
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > MaxPromptLength) return null;
        ImageModelChoice? model = args.TryGetValue("profileId", out object? id)
            ? choices.FirstOrDefault(c => c.ProfileId == ReadString(id)) : choices[0];
        if (model == null) return null;
        string? size = args.TryGetValue("size", out object? value) ? ReadString(value) : model.Sizes[0];
        return size != null && model.Sizes.Contains(size) ? new(model, prompt, size) : null;
    }

    private static string? ReadString(object? value) => value switch
    {
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        _ => null
    };

    private async Task<ToolResult> GenerateAsync(string agentId, IAgentUserContext user, FileAssetScope scope,
        IReadOnlyList<ImageModelChoice> choices, IReadOnlyDictionary<string, object?> args, CancellationToken ct)
    {
        ImageRequest? request = Parse(choices, args);
        if (request == null)
            return ToolResult.Error("Check prompt, profileId and allowed size for this model.", "invalid_arguments");

        try
        {
            byte[]? bytes = await models.GenerateAsync(agentId, scope.TenantId, user, request.Model,
                request.Size, request.Prompt, ct).ConfigureAwait(false);
            if (bytes == null)
                return ToolResult.Error("Image model unavailable or access changed. Start a new turn.", "image_model_unavailable");

            string extension = ValidateImage(bytes, request.Size);
            using MemoryStream content = new(bytes, writable: false);
            FileAsset asset = await files.UploadAsync(new FileAssetCreateRequest
            {
                FileName = $"image-{Guid.NewGuid():N}.{extension}",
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
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
            or JsonException or AgentException or FormatException)
        {
            return ToolResult.Error("Generation or storage failed. Do not retry automatically.", "image_generation_failed");
        }
    }

    private static string ValidateImage(byte[] bytes, string size)
    {
        using SKData raw = SKData.CreateCopy(bytes);
        using SKCodec? codec = SKCodec.Create(raw);
        if (codec == null || $"{codec.Info.Width}x{codec.Info.Height}" != size) throw new InvalidDataException();
        string extension = codec.EncodedFormat switch
        {
            SKEncodedImageFormat.Png => "png",
            SKEncodedImageFormat.Jpeg => "jpg",
            SKEncodedImageFormat.Webp => "webp",
            _ => throw new InvalidDataException()
        };
        // 尺寸已受绑定上限限制。仅检查头部会把截断的响应保存为正常附件。
        using SKBitmap bitmap = new(codec.Info.Width, codec.Info.Height);
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success) throw new InvalidDataException();
        return extension;
    }
}
