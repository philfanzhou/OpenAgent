using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Contracts.Security;
using OpenAgent.Runtime.Acp.Protocol;
using Xunit;

namespace OpenAgent.Runtime.Tests;

public sealed class AcpPromptTests
{
    [Fact]
    public void Build_Replay_PreservesHistoryAndInlineImagesInOrder()
    {
        RuntimeMessage[] messages =
        [
            new("user", "earlier", [new("image/png", new byte[] { 1 })]),
            new("assistant", "answer"),
            new("user", "continue", [new("text/plain", new byte[] { 2 }), new("image/jpeg", new byte[] { 3 })])
        ];

        ContentBlock[] prompt = AcpPrompt.Build(messages, [], null, 1024);

        Assert.Collection(prompt,
            item =>
            {
                ResourceContents history = Assert.IsType<EmbeddedResource>(item).Resource;
                Assert.Equal("openagent://conversation/history", history.Uri);
                Assert.Equal("""[{"role":"user","content":"earlier"},{"role":"assistant","content":"answer"}]""", history.Text);
            },
            item => Assert.Equal("continue", Assert.IsType<TextContent>(item).Text),
            item => Assert.Equal(new ImageContent("AQ==", "image/png"), item),
            item => Assert.Equal(new ImageContent("Aw==", "image/jpeg"), item),
            item => Assert.Contains("3 attachment(s)", Assert.IsType<TextContent>(item).Text));
    }

    [Fact]
    public void Build_Manifest_CountsTowardLimitAndReflectsAvailableTools()
    {
        using MemoryStream lease = new();
        RuntimeFile file = new("id", "a.txt", "text/plain", 1, "hash");
        RuntimeFilePreparation files = new([new(file, "inputs/id/a.txt")], lease)
        {
            Outputs = [new(file, "outputs/a.txt")]
        };
        RuntimeTool[] tools = [new("import_file", "", "{}", (_, _) => throw new NotSupportedException())];
        RuntimeMessage[] messages = [new("user", "continue")];

        ContentBlock[] prompt = AcpPrompt.Build(messages, tools, files, 2048);

        Assert.Equal(2, prompt.Length);
        string manifest = Assert.IsType<TextContent>(prompt[^1]).Text;
        Assert.Contains("inputs/id/a.txt", manifest);
        Assert.Contains("outputs/a.txt", manifest);
        Assert.Contains("import_file", manifest);
        Assert.DoesNotContain("list_files", manifest);
        Assert.DoesNotContain("publish_files", manifest);
        int limit = manifest.Length + messages[0].Content.Length;
        Assert.Equal(prompt, AcpPrompt.Build(messages, tools, files, limit));
        AgentException error = Assert.Throws<AgentException>(() => AcpPrompt.Build(messages, tools, files, limit - 1));
        Assert.Equal(AgentErrorCode.InvalidRequest, error.ErrorCode);
    }
}
