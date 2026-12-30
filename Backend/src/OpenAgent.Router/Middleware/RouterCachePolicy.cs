using System.Text.Json;

namespace OpenAgent.Router.Middleware;

internal static class RouterCachePolicy
{
    internal static bool IsStreamingRequest(HttpRequest request)
    {
        ReadOnlySpan<char> remaining = request.Path.Value.AsSpan();
        while (remaining.Length > 0)
        {
            int slash = remaining.LastIndexOf('/');
            ReadOnlySpan<char> segment = slash >= 0 ? remaining[(slash + 1)..] : remaining;
            remaining = slash >= 0 ? remaining[..slash] : [];
            if (segment.Length == 0)
            {
                continue;
            }

            if (segment.Equals("stream", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("sse", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            break;
        }

        foreach (string? value in request.Headers.Accept)
        {
            if (value?.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase) == true)
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsStreamingContentType(string? contentType)
    {
        return contentType?.StartsWith(
            "text/event-stream",
            StringComparison.OrdinalIgnoreCase) == true
            || contentType?.StartsWith(
                "application/x-ndjson",
                StringComparison.OrdinalIgnoreCase) == true;
    }

    internal static bool IsSuccessful(int statusCode) => statusCode is >= 200 and < 300;

    internal static bool IsQueryRequestCacheable(
        HttpRequest request,
        RequestBodySnapshot snapshot)
    {
        if (snapshot.IsOversized
            || snapshot.Digest.Length == 0
            || request.Headers["X-Conversation-Id"].Count > 0
            || HasDirective(request.Headers.CacheControl, "no-store")
            || HasDirective(request.Headers.CacheControl, "no-cache"))
        {
            return false;
        }

        using JsonDocument document = JsonDocument.Parse(snapshot.CanonicalBody);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (root.TryGetProperty("fileIds", out JsonElement fileIds)
            && fileIds.ValueKind == JsonValueKind.Array
            && fileIds.GetArrayLength() > 0)
        {
            return false;
        }

        if (!root.TryGetProperty("context", out JsonElement context)
            || context.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return true;
        }

        if (context.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (JsonProperty property in context.EnumerateObject())
        {
            if (!property.Name.Equals("agentId", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsQueryResponseCacheable(HttpResponse response)
    {
        if (!IsSuccessful(response.StatusCode)
            || IsStreamingContentType(response.ContentType)
            || response.ContentType?.StartsWith(
                "application/json",
                StringComparison.OrdinalIgnoreCase) != true
            || response.Headers.SetCookie.Count > 0
            || !HasDirective(response.Headers.CacheControl, "public")
            || HasDirective(response.Headers.CacheControl, "private")
            || HasDirective(response.Headers.CacheControl, "no-store")
            || HasDirective(response.Headers.CacheControl, "no-cache"))
        {
            return false;
        }

        string vary = response.Headers.Vary.ToString();
        return !vary.Contains("authorization", StringComparison.OrdinalIgnoreCase)
            && !vary.Contains("cookie", StringComparison.OrdinalIgnoreCase)
            && !vary.Contains("x-user-id", StringComparison.OrdinalIgnoreCase)
            && !vary.Contains("x-conversation-id", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasDirective(string? values, string directive)
    {
        if (string.IsNullOrWhiteSpace(values))
        {
            return false;
        }

        ReadOnlySpan<char> remaining = values.AsSpan();
        while (!remaining.IsEmpty)
        {
            int comma = remaining.IndexOf(',');
            ReadOnlySpan<char> segment = (comma >= 0 ? remaining[..comma] : remaining).Trim();
            remaining = comma >= 0 ? remaining[(comma + 1)..] : [];
            if (segment.IsEmpty)
            {
                continue;
            }

            if (segment.Equals(directive, StringComparison.OrdinalIgnoreCase)
                || (segment.Length > directive.Length
                    && segment.StartsWith(directive, StringComparison.OrdinalIgnoreCase)
                    && segment[directive.Length] == '='))
            {
                return true;
            }
        }

        return false;
    }
}
