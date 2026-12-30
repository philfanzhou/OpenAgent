using System.Security.Cryptography;
using System.Text;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Runtime.Acp.Protocol;
using OpenAgent.Contracts.Requests;

namespace OpenAgent.Runtime;

/// <summary>Applies ACP replacement/null/chunk semantics; display summaries never become replay history.</summary>
internal sealed class AcpCompactionMapper(string sessionId, string? modelId = null)
{
    private const int MaxSummaryCharacters = 65_536;
    private readonly Dictionary<string, State> _states = [];

    // Per prompt and selected model. Never borrow observations across content, tools or a new attempt.
    private Observation? _last;
    private string? _awaiting;

    internal void BreakSequence()
    {
        foreach (var state in _states.Values)
            if (state.Status == "in_progress") state.Ambiguous = true;
        ClearObservation();
    }

    private void ClearObservation()
    {
        _last = null;
        _awaiting = null;
    }

    internal ContextSummary? Observe(ContextWindowSnapshot? window)
    {
        string? id = _awaiting;
        BreakSequence();
        if (window is null || string.IsNullOrWhiteSpace(modelId) || sessionId == "unknown")
            return null;
        if (HasInProgress()) return null;
        _last = new(window, DateTimeOffset.UtcNow);
        if (id is null) return null;
        State state = _states[id];
        if (state.Before is { } prior && prior.Window.Size != window.Size) return null;
        state.After = _last;
        return Build(id, state);
    }

    internal ContextSummary Map(SessionUpdate update)
    {
        string id = update switch
        {
            CompactionUpdate patch => patch.CompactionId,
            CompactionSummaryChunk chunk => chunk.CompactionId,
            _ => throw new ArgumentException("Expected a compaction update.")
        };
        if (!_states.TryGetValue(id, out State? state))
        {
            if (_states.Count >= 128) throw new InvalidOperationException("Too many compaction entities in one turn.");
            bool overlapping = HasInProgress();
            _states[id] = state = new(ComputeCompressionId(sessionId, id))
            {
                Before = !overlapping && update is CompactionUpdate { Status: "in_progress" } ? _last : null,
                Ambiguous = overlapping
            };
            if (overlapping)
                foreach (State other in _states.Values)
                    if (other.Status == "in_progress")
                        other.Ambiguous = true;
            ClearObservation();
        }
        if (update is CompactionUpdate patchUpdate)
        {
            if (state.Status == "in_progress")
            {
                state.Status = patchUpdate.Status;
                if (state.Status == "completed" && !state.Ambiguous)
                    _awaiting = id;
            }
            if (patchUpdate.Summary.IsDefined)
            {
                state.Summary = ConcatTextBlocks(patchUpdate.Summary.Value ?? []);
            }
            if (patchUpdate.Error.IsDefined)
            {
                // Provider error text can contain credentials; persist only a fixed diagnostic.
                state.Error = patchUpdate.Error.IsNull ? null : "Runtime compaction failed. Refer to the turn TraceId.";
            }
        }
        else if (update is CompactionSummaryChunk { Content: TextContent text })
        {
            state.Summary += text.Text;
        }
        if (state.Summary.Length > MaxSummaryCharacters)
        {
            state.Summary = state.Summary[..MaxSummaryCharacters];
        }
        return Build(id, state);
    }

    private bool HasInProgress()
    {
        foreach (State state in _states.Values)
            if (state.Status == "in_progress") return true;
        return false;
    }

    private static string ComputeCompressionId(string sessionId, string id) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId + "\0" + id)));

    private static string ConcatTextBlocks(ContentBlock[] blocks)
    {
        StringBuilder builder = new();
        foreach (ContentBlock block in blocks)
            if (block is TextContent text) builder.Append(text.Text);
        return builder.ToString();
    }

    private ContextSummary Build(string id, State state)
    {
        return new ContextSummary
        {
            CompressionId = state.CompressionId,
            Strategy = "runtime", Trigger = "Runtime", IsRuntimeEvent = true,
            RuntimeSessionId = sessionId, RuntimeCompactionId = id,
            Status = state.Status switch
            {
                "completed" => "Succeeded", "failed" => "Failed", "cancelled" => "Cancelled",
                "in_progress" => "InProgress", _ => state.Status
            },
            Summary = state.Summary.Length == 0 ? null : state.Summary,
            ModelId = modelId, WindowBefore = state.Before?.Window, WindowAfter = state.After?.Window,
            WindowBeforeAt = state.Before?.At, WindowAfterAt = state.After?.At,
            Error = state.Error, LastCompressedAt = state.StartedAt
        };
    }

    private sealed record Observation(ContextWindowSnapshot Window, DateTimeOffset At);

    private sealed class State(string compressionId)
    {
        internal readonly string CompressionId = compressionId;
        internal Observation? Before;
        internal Observation? After;
        internal bool Ambiguous;
        internal string Status = "in_progress";
        internal string Summary = string.Empty;
        internal string? Error;
        internal DateTimeOffset StartedAt = DateTimeOffset.UtcNow;
    }
}
