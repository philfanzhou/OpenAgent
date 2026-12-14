using OpenAgent.Application.Conversation;
using Xunit;

namespace OpenAgent.Application.Tests.Conversation;

public sealed class ConversationTitleTests
{
    [Theory]
    [InlineData("Credential refresh tokens", "Credential refresh tokens")]
    [InlineData("  Credential\nrefresh\ttokens  ", "Credential refresh tokens")]
    [InlineData("\"Credential refresh tokens\"", "Credential refresh tokens")]
    [InlineData("Title: Credential refresh tokens", "Credential refresh tokens")]
    [InlineData("标题：凭证刷新", "凭证刷新")]
    [InlineData("“凭证 刷新”", "凭证 刷新")]
    [InlineData("  \"Title: Credential\nrefresh tokens\"  ", "Credential refresh tokens")]
    [InlineData("\"Say \"hi\" now\"", "Say \"hi\" now")]
    public void NormalizeGenerated_CleansPresentationNoise(string title, string expected)
    {
        Assert.Equal(expected, ConversationTitle.NormalizeGenerated(title));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n ")]
    [InlineData("Title:")]
    [InlineData("\"\"")]
    public void NormalizeGenerated_NothingLeft_ReturnsNull(string? title)
    {
        Assert.Null(ConversationTitle.NormalizeGenerated(title));
    }

    [Fact]
    public void NormalizeGenerated_QuotesInsideTitle_AreKept()
    {
        Assert.Equal("\"To be\" analysis", ConversationTitle.NormalizeGenerated("\"To be\" analysis"));
    }

    [Fact]
    public void NormalizeGenerated_OverlongTitle_CapsLengthWithoutSplittingSurrogatePair()
    {
        Assert.Equal(ConversationTitle.MaxGeneratedLength, ConversationTitle.NormalizeGenerated(new string('a', 150))!.Length);

        // 上限位置落在 emoji 的两个代理项之间：连同整个字符一起舍弃，不留半个代理项。
        string? capped = ConversationTitle.NormalizeGenerated(
            new string('a', ConversationTitle.MaxGeneratedLength - 1) + "😀" + new string('b', 10));

        Assert.Equal(ConversationTitle.MaxGeneratedLength - 1, capped!.Length);
        Assert.All(capped, character => Assert.False(char.IsSurrogate(character)));
    }
}
