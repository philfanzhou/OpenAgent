using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace OpenAgent.Router.Observability;

internal static class RouterHttpLog
{
    private const int MaxHeaderValueLength = 512;
    private const int MaxBodyLength = 16 * 1024;

    internal static string FormatRequestHeaders(HttpRequestMessage request)
    {
        List<HeaderEntry> ordered = [];
        AddOrdered(ordered, request.Headers);
        if (request.Content != null)
        {
            AddOrdered(ordered, request.Content.Headers);
        }

        return FormatOrdered(ordered);
    }

    internal static string FormatResponseHeaders(HttpResponseMessage response)
    {
        List<HeaderEntry> ordered = [];
        AddOrdered(ordered, response.Headers);
        if (response.Content != null)
        {
            AddOrdered(ordered, response.Content.Headers);
        }

        return FormatOrdered(ordered);
    }

    internal static string FormatResponseHeaders(IHeaderDictionary headers)
    {
        List<DictionaryHeaderEntry> ordered = [];
        foreach (KeyValuePair<string, StringValues> header in headers)
        {
            InsertOrdered(ordered, new DictionaryHeaderEntry(header.Key, header.Value));
        }

        if (ordered.Count == 0)
        {
            return string.Empty;
        }

        StringBuilder builder = new(ordered.Count * 32);
        for (int index = 0; index < ordered.Count; index++)
        {
            if (index > 0)
            {
                builder.Append("; ");
            }

            DictionaryHeaderEntry entry = ordered[index];
            builder.Append(entry.Key).Append('=');
            bool sensitive = IsSensitiveHeader(entry.Key);
            bool first = true;
            foreach (string? value in entry.Values)
            {
                if (!first)
                {
                    builder.Append(',');
                }

                first = false;
                if (sensitive)
                {
                    builder.Append("[REDACTED]");
                }
                else
                {
                    AppendSanitizedHeaderValue(builder, value ?? string.Empty);
                }
            }
        }

        return builder.ToString();
    }

    internal static string FormatBody(string body)
    {
        string sanitized = body.IndexOf('\r') < 0 && body.IndexOf('\n') < 0
            ? body
            : body
                .Replace("\r", "\\r", StringComparison.Ordinal)
                .Replace("\n", "\\n", StringComparison.Ordinal);
        return sanitized.Length <= MaxBodyLength
            ? sanitized
            : $"{sanitized[..MaxBodyLength]}... [truncated]";
    }

    private static void AddOrdered(List<HeaderEntry> ordered, IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers)
    {
        foreach (KeyValuePair<string, IEnumerable<string>> header in headers)
        {
            InsertOrdered(ordered, new HeaderEntry(header.Key, header.Value));
        }
    }

    private static void InsertOrdered(List<HeaderEntry> ordered, HeaderEntry entry)
    {
        int index = ordered.Count;
        while (index > 0 && StringComparer.OrdinalIgnoreCase.Compare(ordered[index - 1].Key, entry.Key) > 0)
        {
            index--;
        }

        ordered.Insert(index, entry);
    }

    private static void InsertOrdered(List<DictionaryHeaderEntry> ordered, DictionaryHeaderEntry entry)
    {
        int index = ordered.Count;
        while (index > 0 && StringComparer.OrdinalIgnoreCase.Compare(ordered[index - 1].Key, entry.Key) > 0)
        {
            index--;
        }

        ordered.Insert(index, entry);
    }

    private static string FormatOrdered(List<HeaderEntry> ordered)
    {
        if (ordered.Count == 0)
        {
            return string.Empty;
        }

        StringBuilder builder = new(ordered.Count * 32);
        for (int index = 0; index < ordered.Count; index++)
        {
            if (index > 0)
            {
                builder.Append("; ");
            }

            HeaderEntry entry = ordered[index];
            builder.Append(entry.Key).Append('=');
            bool sensitive = IsSensitiveHeader(entry.Key);
            bool first = true;
            foreach (string? value in entry.Values)
            {
                if (!first)
                {
                    builder.Append(',');
                }

                first = false;
                if (sensitive)
                {
                    builder.Append("[REDACTED]");
                }
                else
                {
                    AppendSanitizedHeaderValue(builder, value ?? string.Empty);
                }
            }
        }

        return builder.ToString();
    }

    private static void AppendSanitizedHeaderValue(StringBuilder builder, string value)
    {
        if (value.IndexOf('\r') >= 0 || value.IndexOf('\n') >= 0)
        {
            value = value
                .Replace("\r", "\\r", StringComparison.Ordinal)
                .Replace("\n", "\\n", StringComparison.Ordinal);
        }

        if (value.Length <= MaxHeaderValueLength)
        {
            builder.Append(value);
            return;
        }

        builder.Append(value, 0, MaxHeaderValueLength).Append("... [truncated]");
    }

    private static bool IsSensitiveHeader(string name) =>
        name.StartsWith("X-OpenAgent-Scope", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("X-OpenAgent-Channel-", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
        || name.Equals("baggage", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Correlation-Context", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase)
        || name.Contains("api-key", StringComparison.OrdinalIgnoreCase)
        || name.Contains("apikey", StringComparison.OrdinalIgnoreCase)
        || name.Contains("secret", StringComparison.OrdinalIgnoreCase)
        || name.Contains("password", StringComparison.OrdinalIgnoreCase)
        || name.Contains("token", StringComparison.OrdinalIgnoreCase);

    private readonly record struct HeaderEntry(string Key, IEnumerable<string> Values);

    private readonly record struct DictionaryHeaderEntry(string Key, StringValues Values);
}
