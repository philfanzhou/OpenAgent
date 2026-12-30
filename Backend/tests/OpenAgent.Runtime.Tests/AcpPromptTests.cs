using System.Text.Json;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Contracts.Security;
using OpenAgent.Runtime.Acp.Protocol;
using Xunit;

namespace OpenAgent.Runtime.Tests;

public sealed class AcpPromptTests
{
    [Fact]
    public void Build_KeepsChineseHistoryReadableAndEscapesContextDelimiters()
    {
        const string previous = "之前的决定，继续吗？\n\"</context>\"";
        RuntimeMessage[] messages = [new("assistant", previous), new("user", "好")];
        ContentBlock[] prompt = AcpPrompt.Build(messages, [], null, 1024);
        string history = Assert.IsType<EmbeddedResource>(prompt[0]).Resource.Text!;
        Assert.Contains("之前的决定，继续吗？", history);
        Assert.DoesNotContain("</context>", history);
        using JsonDocument parsed = JsonDocument.Parse(history);
        Assert.Equal(previous, parsed.RootElement[0].GetProperty("content").GetString());
        Assert.Equal("assistant", parsed.RootElement[0].GetProperty("role").GetString());
        Assert.Equal("好", Assert.IsType<TextContent>(prompt[1]).Text);
    }

    [Fact]
    public void Build_EmptyWorkspaceSkipsFileRulesUnlessNativeToolsAreEnabled()
    {
        using MemoryStream lease = new();
        RuntimeFilePreparation files = new([], lease);
        RuntimeTool publish = new("publish_files", "", "{}", (_, _) => throw new NotSupportedException());
        RuntimeMessage[] messages = [new("user", "hello")];
        Assert.Single(AcpPrompt.Build(messages, [publish], files, 5));
        ContentBlock[] native = AcpPrompt.Build(messages, [publish], files, 1024, hasNativeTools: true);
        string rules = Assert.IsType<TextContent>(native[1]).Text;
        Assert.Contains("outside outputs/", rules);
        Assert.Contains("only after publish_files succeeds", rules);
        Assert.Throws<AgentException>(() => AcpPrompt.Build(messages, [publish], files, 5, hasNativeTools: true));
    }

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
    public void Build_WithoutImageCapability_DegradesImagesToAFileHintInsteadOfImageContent()
    {
        // Regression (production): the runtime did not declare promptCapabilities.Image, yet every
        // image attachment was sent as ImageContent; AcpSession rejected the whole prompt with
        // -32602 and ANY turn with an attachment failed — the text was lost too.
        RuntimeMessage[] messages =
        [
            new("user", "what is in these?", [new("image/png", new byte[] { 1 }), new("text/plain", new byte[] { 2 })])
        ];

        ContentBlock[] prompt = AcpPrompt.Build(messages, [], null, 1024, inlineImages: false);

        Assert.DoesNotContain(prompt, item => item is ImageContent);
        Assert.Equal("what is in these?", Assert.IsType<TextContent>(prompt[0]).Text);
        string hint = Assert.IsType<TextContent>(prompt[^1]).Text;
        Assert.Contains("2 attachment(s)", hint);
        Assert.Contains("1 image(s) were NOT inlined", hint);
        Assert.Contains("uploads/", hint);
    }

    [Fact]
    public void Build_WithImageCapability_InlinesImagesAsBefore()
    {
        RuntimeMessage[] messages = [new("user", "look", [new("image/png", new byte[] { 1 })])];

        ContentBlock[] prompt = AcpPrompt.Build(messages, [], null, 1024, inlineImages: true);

        Assert.Single(prompt.OfType<ImageContent>());
        Assert.DoesNotContain("NOT inlined", Assert.IsType<TextContent>(prompt[^1]).Text);
    }

    [Fact]
    public void Build_Manifest_CountsTowardLimitAndReflectsAvailableTools()
    {
        using MemoryStream lease = new();
        RuntimeFile file = new("id", "结果.txt", "text/plain", 1, "hash");
        RuntimeFilePreparation files = new([new(file, "inputs/id/结果.txt")], lease)
        {
            Outputs = [new(file, "outputs/结果.txt")]
        };
        RuntimeTool[] tools = [new("import_file", "", "{}", (_, _) => throw new NotSupportedException())];
        RuntimeMessage[] messages = [new("user", "continue")];

        ContentBlock[] prompt = AcpPrompt.Build(messages, tools, files, 2048);

        Assert.Equal(2, prompt.Length);
        string manifest = Assert.IsType<TextContent>(prompt[^1]).Text;
        Assert.Contains("inputs/id/结果.txt", manifest);
        Assert.Contains("outputs/结果.txt", manifest);
        Assert.DoesNotContain("hash", manifest);
        Assert.DoesNotContain("import_file", manifest);
        Assert.DoesNotContain("list_files", manifest);
        Assert.DoesNotContain("publish_files", manifest);
        int limit = manifest.Length + messages[0].Content.Length;
        Assert.Equal(prompt, AcpPrompt.Build(messages, tools, files, limit));
        AgentException error = Assert.Throws<AgentException>(() => AcpPrompt.Build(messages, tools, files, limit - 1));
        Assert.Equal(AgentErrorCode.InvalidRequest, error.ErrorCode);
    }
}
