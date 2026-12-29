using OpenAgent.Contracts.Configuration;

namespace OpenAgent.Engine.Redis;

internal static class ModelConfigValidation
{
    internal static bool IsValid(OpenCodeModelConfig model) =>
        Enum.IsDefined(model.Modality) && IsValidConnection(model.ModelId, model.Endpoint, model.ContextTokens, model.Format);

    internal static bool IsValid(LlmProviderProfile profile) =>
        !string.IsNullOrWhiteSpace(profile.TenantId)
        && !string.IsNullOrWhiteSpace(profile.Id)
        && Enum.IsDefined(profile.Modality)
        && (profile.Format == ApiFormat.OpenAIImages
            ? !string.IsNullOrWhiteSpace(profile.ModelId) && profile.ContextTokens >= 0
                && OpenAIImagesEndpoint.TryGetBaseUrl(profile.Endpoint, out _)
            : IsValidConnection(profile.ModelId, profile.Endpoint, profile.ContextTokens, profile.Format));

    private static bool IsValidConnection(string modelId, string endpointValue, int contextTokens, ApiFormat format) =>
        !string.IsNullOrWhiteSpace(modelId)
        && Enum.IsDefined(format)
        && !format.IsImageGeneration()
        && contextTokens > 0 && Uri.TryCreate(endpointValue, UriKind.Absolute, out Uri? endpoint)
        && (endpoint.Scheme == Uri.UriSchemeHttp || endpoint.Scheme == Uri.UriSchemeHttps);
}
