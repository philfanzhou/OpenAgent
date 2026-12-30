namespace OpenAgent.Runtime.Acp.Rpc;

/// <summary>
/// Limits and timeouts applied to one ACP connection. The numeric bounds are validated when the connection starts.
/// </summary>
public sealed record AcpConnectionOptions
{
    /// <summary>Maximum number of outbound requests that may await a response at the same time.</summary>
    public int MaxPendingRequests { get; init; } = 128;
    /// <summary>Maximum number of inbound requests handled at the same time; also the largest accepted request batch.</summary>
    public int MaxIncomingRequests { get; init; } = 128;
    /// <summary>Capacity of the update queue of a single session; an overflow fails that update buffer.</summary>
    public int MaxQueuedUpdates { get; init; } = 1024;
    /// <summary>Maximum number of bytes held for queued session updates and for inbound request parameters.</summary>
    public long MaxBufferedBytes { get; init; } = 64 * 1024 * 1024;
    /// <summary>Maximum number of sessions bound to the connection at the same time.</summary>
    public int MaxSessions { get; init; } = 32;
    /// <summary>Keep a shared connection open after a session buffer overflow or unconfirmed cancellation.</summary>
    public bool IsolateSessionFailures { get; init; }
    /// <summary>Deadline of a single request; <see cref="Timeout.InfiniteTimeSpan"/> disables it.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>Grace period for sending the cancellation notice after a request timed out or was cancelled.</summary>
    public TimeSpan CancelGracePeriod { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Deadline for closing the transport and for draining in-flight work during shutdown.</summary>
    public TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>
    /// Observes an unexpected exception thrown by a registered request handler. The library
    /// itself carries no logging dependency; the host supplies this so that an agent-side
    /// tool crash is not reduced to an opaque -32603 with no stack trace anywhere.
    /// Exceptions thrown by the observer itself are ignored.
    /// </summary>
    public Action<Exception, string>? OnHandlerException { get; init; }
}
