namespace OpenAgent.Router;

/// <summary>Classify the route action without changing the path sent to the provider.</summary>
internal static class ChatAction
{
    internal static string? StreamingName(string? action)
    {
        ReadOnlySpan<char> name = action.AsSpan();
        if (name.Length > 0 && name[^1] == '/')
        {
            name = name[..^1];
        }

        if (name.Equals("stream", StringComparison.OrdinalIgnoreCase))
        {
            return "stream";
        }

        return name.Equals("sse", StringComparison.OrdinalIgnoreCase) ? "sse" : null;
    }
}
