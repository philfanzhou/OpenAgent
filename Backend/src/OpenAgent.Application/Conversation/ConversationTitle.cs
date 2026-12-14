using System.Text.RegularExpressions;

namespace OpenAgent.Application.Conversation;

/// <summary>运行时生成的会话标题入库前的清理：只做不改写语义的规范化。</summary>
internal static class ConversationTitle
{
    /// <summary>与 OpenCode 自身的标题上限一致；超长标题对单行列表没有展示价值。</summary>
    internal const int MaxGeneratedLength = 100;

    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // 模型偶尔给标题带上 "Title:" 标签或包裹引号；侧栏与顶栏只显示单行文本。
    private static readonly Regex Label = new(
        @"^\s*(?:title|标题)\s*[:：]\s*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>返回可入库的标题；清理后为空时返回 null，表示不更新标题。</summary>
    internal static string? NormalizeGenerated(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        // 先去引号再去标签："Title: xxx" 这类包裹在引号里的标签在第一步之后才露出开头。
        string normalized = UnwrapQuotes(Label.Replace(UnwrapQuotes(title.Trim()), string.Empty).Trim());
        normalized = Whitespace.Replace(normalized, " ").Trim();
        if (normalized.Length == 0)
        {
            return null;
        }
        if (normalized.Length <= MaxGeneratedLength)
        {
            return normalized;
        }

        // 不切断代理对：半个代理项无法按 UTF-8 写入数据库。
        int length = char.IsHighSurrogate(normalized[MaxGeneratedLength - 1]) ? MaxGeneratedLength - 1 : MaxGeneratedLength;
        return normalized[..length].TrimEnd();
    }

    /// <summary>只去掉成对包裹整段标题的引号；标题内部作为内容的引号保留。</summary>
    private static string UnwrapQuotes(string value)
    {
        while (value.Length >= 2
            && ((value[0] == '"' && value[^1] == '"') || (value[0] == '“' && value[^1] == '”')))
        {
            value = value[1..^1].Trim();
        }
        return value;
    }
}
