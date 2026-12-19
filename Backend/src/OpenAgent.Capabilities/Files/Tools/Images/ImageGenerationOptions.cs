namespace OpenAgent.Capabilities.Files.Tools.Images;

internal sealed class ImageGenerationOptions
{
    public bool Enabled { get; init; }
    public string ApiKey { get; init; } = "";
    public string Model { get; init; } = "";
    public string TenantId { get; init; } = "";
    public string AgentId { get; init; } = "";
}
