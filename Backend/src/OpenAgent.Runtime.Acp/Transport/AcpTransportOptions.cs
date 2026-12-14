namespace OpenAgent.Runtime.Acp.Transport;

/// <summary>Framing limits applied to one ACP transport.</summary>
public sealed record AcpTransportOptions
{
    /// <summary>Maximum size in bytes of a single message body, excluding the newline delimiter.</summary>
    public int MaxMessageBytes { get; init; } = 32 * 1024 * 1024;

    /// <summary>Keep the underlying input and output streams open when the transport shuts down.</summary>
    public bool LeaveOpen
    {
        get; init;
    }
}
