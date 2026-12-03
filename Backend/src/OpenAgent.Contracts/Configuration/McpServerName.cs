using System.Text.RegularExpressions;

namespace OpenAgent.Contracts.Configuration;

/// <summary>
/// MCP server naming rule shared by management validation and runtime passthrough.
/// Harnesses prefix tool names with the server name (OpenCode "{server}_{tool}",
/// Pi "mcp__{server}__{tool}") and keep only [A-Za-z0-9_-], replacing every other
/// character with "_". A valid name therefore reaches every harness unchanged;
/// names stored before this rule are normalized with the same replacement first.
/// </summary>
public static class McpServerName
{
    /// <summary>Leaves room for tool names: providers limit tool names to 64 characters.</summary>
    public const int MaxLength = 32;

    /// <summary>The platform tool bridge is itself an MCP server named "openagent"; a tenant server with that name would shadow it.</summary>
    public const string ReservedPrefix = "openagent";

    /// <summary>Requirements for API error responses.</summary>
    public static readonly string Requirements =
        $"MCP name must be 1-{MaxLength} characters of letters, digits, '_' or '-', and must not be or start with the reserved name '{ReservedPrefix}'.";

    private static readonly Regex Pattern = new("^[A-Za-z0-9_-]+$", RegexOptions.Compiled);

    public static bool IsValid(string? name) =>
        !string.IsNullOrEmpty(name)
        && name.Length <= MaxLength
        && Pattern.IsMatch(name)
        && !IsReserved(name);

    /// <summary>"openagent" itself and names that extend it with "_" or "-", in any casing.</summary>
    public static bool IsReserved(string name) =>
        name.Equals(ReservedPrefix, StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(ReservedPrefix + "_", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(ReservedPrefix + "-", StringComparison.OrdinalIgnoreCase);

    /// <summary>The name a harness uses in tool names; valid names are returned as-is.</summary>
    public static string RuntimeName(string name)
    {
        if (name.Length == 0)
        {
            return "server";
        }
        if (Pattern.IsMatch(name))
        {
            return name;
        }
        return string.Create(name.Length, name, static (target, source) =>
        {
            for (int index = 0; index < source.Length; index++)
            {
                char character = source[index];
                target[index] = char.IsAsciiLetterOrDigit(character) || character is '-' or '_' ? character : '_';
            }
        });
    }
}
