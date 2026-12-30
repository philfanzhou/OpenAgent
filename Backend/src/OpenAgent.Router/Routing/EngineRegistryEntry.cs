using System.Text.Json.Serialization;

namespace OpenAgent.Router;

public sealed class EngineRegistryEntry
{
    private string? _endpoint;

    public string EngineId { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; }
    public int Load { get; set; }
    public DateTime LastHeartbeat { get; set; }
    public string[] Intents { get; set; } = [];

    [JsonIgnore]
    public string Endpoint => _endpoint ??= new UriBuilder("http", Host, Port).Uri.GetLeftPart(UriPartial.Authority);
}
