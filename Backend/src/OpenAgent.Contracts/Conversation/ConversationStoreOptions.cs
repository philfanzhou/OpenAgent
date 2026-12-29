namespace OpenAgent.Contracts.Conversation;

public sealed class ConversationStoreOptions
{
    public const string SectionName = "ConversationStore";

    /// <summary>
    /// 会话标题截取的最大字符数。首轮用户消息截取前 N 个字符作为初始标题。默认 50。
    /// </summary>
    public int TitleTruncateLength { get; set; } = 50;

    /// <summary>在标题列的长度上限内截取，避免把 UTF-16 代理对截断。</summary>
    public static string? TruncateTitle(string? title, int limit)
    {
        if (string.IsNullOrEmpty(title) || limit <= 0) return null;
        limit = Math.Min(limit, 512);
        if (title.Length <= limit) return title;
        if (char.IsHighSurrogate(title[limit - 1])) limit--;
        return limit == 0 ? null : title[..limit];
    }
}
