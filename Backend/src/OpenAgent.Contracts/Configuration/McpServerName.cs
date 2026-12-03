using System.Text.RegularExpressions;

namespace OpenAgent.Contracts.Configuration;

/// <summary>
/// MCP server naming rule shared by management validation and runtime passthrough:
/// harnesses build tool names from the server name and keep only [A-Za-z0-9_-];
/// "openagent" is the platform tool bridge, which a same-named server would shadow.
/// </summary>
public static class McpServerName
{
    /// <summary>Leaves room for the tool name within the 64 characters providers allow.</summary>
    public const int MaxLength = 32;

    public const string ReservedPrefix = "openagent";

    public static readonly string Requirements =
        $"MCP name must be 1-{MaxLength} characters of letters, digits, '_' or '-'. "
        + $"It cannot be '{ReservedPrefix}' or start with '{ReservedPrefix}_' or '{ReservedPrefix}-'.";

    private static readonly Regex Pattern = new(@"\A[A-Za-z0-9_-]+\z", RegexOptions.Compiled);

    public static bool IsValid(string? name) =>
        !string.IsNullOrEmpty(name)
        && name.Length <= MaxLength
        && Pattern.IsMatch(name)
        && !IsReserved(name);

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
