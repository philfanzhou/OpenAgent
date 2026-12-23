using Microsoft.Extensions.AI;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Files;
using OpenAgent.Application.Mapping;
using Xunit;

namespace OpenAgent.Application.Tests.Runtime;

public sealed class AgentMessageAdapterTests
{
    [Fact]
    public void ToStored_ReasoningOnlyAssistantMessage_PersistsReasoningMetadata()
    {
        ChatMessage response = new(
            ChatRole.Assistant,
            [new TextReasoningContent("Inspect the uploaded file before answering.")]);
        int sequence = 1;

        ConversationMessage stored = Assert.Single(AgentMessageAdapter.ToStored([response], ref sequence));

        Assert.Equal("assistant", stored.Role);
        Assert.Equal(string.Empty, stored.Content);
        Assert.Equal("Inspect the uploaded file before answering.", stored.Metadata!.Reasoning);
    }

    [Fact]
    public void ToStored_McpMultiContentResult_PersistsReadableTextNotTypeName()
    {
        // MCP 多内容块结果为 AIContent 数组：持久化必须落成展平文本，
        // 否则下一轮历史回喂 "Microsoft.Extensions.AI.AIContent[]"，
        // 模型看到无意义输出后会反复空参重试同一工具。
        ChatMessage response = new(
            ChatRole.Tool,
            [new FunctionResultContent("call-1",
                new AIContent[] { new TextContent("part-1"), new TextContent("part-2") })]);
        int sequence = 1;

        ConversationMessage stored = Assert.Single(AgentMessageAdapter.ToStored([response], ref sequence));

        Assert.Equal("tool", stored.Role);
        Assert.Equal("part-1\npart-2", stored.Content);
    }

    [Fact]
    public void ToStored_CompactionSummary_PersistsSummaryRole()
    {
        var response = new ChatMessage(ChatRole.Assistant, "Earlier conversation summary")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["openagent:compaction-summary"] = true
            }
        };
        int sequence = 1;

        ConversationMessage stored = Assert.Single(
            AgentMessageAdapter.ToStored([response], ref sequence));
        ChatMessage restored = Assert.IsType<ChatMessage>(AgentMessageAdapter.FromStored(stored));

        Assert.Equal("summary", stored.Role);
        Assert.StartsWith("[Conversation summary]", restored.Text);
    }

    [Fact]
    public void AssociateFiles_AssistantMessage_PersistsMetadataAndReference()
    {
        ConversationMessage message = new()
        {
            MessageId = "message-1",
            Sequence = 1,
            Role = "assistant",
            Content = "Created the requested file."
        };
        FileAsset file = new()
        {
            FileId = "generated-file-1",
            TenantId = "tenant-1",
            OwnerUserId = "user-1",
            FileName = "summary.md",
            MediaType = "text/markdown",
            Length = 12,
            Sha256 = "hash",
            ObjectKey = "files/tenant-1/generated-file-1",
            Source = FileAssetSource.Agent,
            State = FileAssetState.Ready,
            CreatedAt = DateTimeOffset.UtcNow
        };

        ConversationMessage associated = AgentMessageAdapter.AssociateFiles(message, [file]);

        Assert.Equal([file.FileId], associated.FileIds);
        MessageFileMetadata entry = Assert.Single(associated.Metadata!.Files!);
        Assert.Equal(file.FileId, entry.FileId);
        Assert.Equal(file.FileName, entry.FileName);
        Assert.Equal(file.MediaType, entry.MediaType);
        Assert.Equal(file.Length, entry.Length);
        Assert.Equal(file.ObjectKey, entry.ObjectKey);
    }

    [Fact]
    public void FromStored_ToolExchange_PreservesCallIdAndToolName()
    {
        ConversationMessage stored = new()
        {
            MessageId = "message-1",
            Sequence = 1,
            Role = "assistant",
            Content = string.Empty,
            ToolCallId = "read_file:0",
            ToolName = "read_file"
        };

        ChatMessage? restored = AgentMessageAdapter.FromStored(stored);

        FunctionCallContent call = Assert.Single(
            restored!.Contents.OfType<FunctionCallContent>());
        Assert.Equal("read_file:0", call.CallId);
        Assert.Equal("read_file", call.Name);
        Assert.Empty(restored.Contents.OfType<TextContent>());

        var toolReply = new ConversationMessage
        {
            MessageId = "message-2",
            Sequence = 2,
            Role = "tool",
            ToolCallId = "read_file:0",
            Content = "file body"
        };
        ChatMessage? restoredReply = AgentMessageAdapter.FromStored(toolReply);
        var result = Assert.Single(restoredReply!.Contents.OfType<FunctionResultContent>());
        Assert.Equal(call.CallId, result.CallId);
        Assert.Equal("file body", result.Result);
    }

    [Fact]
    public void FromStored_ReasoningToolCall_RestoresReasoningWithoutEmptyText()
    {
        ConversationMessage stored = new()
        {
            MessageId = "message-1",
            Sequence = 1,
            Role = "assistant",
            Content = string.Empty,
            ToolCallId = "call-1",
            ToolName = "load_skill",
            Metadata = new ConversationMessageMetadata
            {
                Reasoning = "Inspect the skill first."
            }
        };

        ChatMessage? restored = AgentMessageAdapter.FromStored(stored);

        Assert.Contains(
            restored!.Contents,
            content => content is TextReasoningContent { Text: "Inspect the skill first." });
        Assert.Empty(restored.Contents.OfType<TextContent>());
    }

    [Fact]
    public void FromStored_EmptyUserRow_Skipped()
    {
        ConversationMessage stored = new()
        {
            MessageId = "message-1",
            Sequence = 1,
            Role = "user",
            Content = string.Empty
        };

        Assert.Null(AgentMessageAdapter.FromStored(stored));
    }

    [Fact]
    public void FromStored_EmptySummaryRow_Skipped()
    {
        ConversationMessage stored = new()
        {
            MessageId = "message-1",
            Sequence = 1,
            Role = "summary",
            Content = "   "
        };

        Assert.Null(AgentMessageAdapter.FromStored(stored));
    }

    [Fact]
    public void FromStored_ToolRowWithoutCallId_Skipped()
    {
        // 缺失 CallId 的 tool 行无法在 wire 上表达，provider 映射会整条丢弃。
        ConversationMessage stored = new()
        {
            MessageId = "message-1",
            Sequence = 1,
            Role = "tool",
            Content = "orphan result",
            ToolCallId = null
        };

        Assert.Null(AgentMessageAdapter.FromStored(stored));
    }

    [Fact]
    public void AttachFile_PdfBinary_AddsMetadataOnlyPlaceholder()
    {
        var message = new ChatMessage(ChatRole.User, "解析这个文件");

        AgentMessageAdapter.AttachFile(message, CreateAsset("report.pdf", "application/pdf", 4));

        Assert.Empty(message.Contents.OfType<DataContent>());
        TextContent placeholder = Assert.Single(
            message.Contents.OfType<TextContent>(), content => content.Text.Contains("[File:"));
        Assert.Contains("[File: report.pdf]", placeholder.Text);
        Assert.Contains("application/pdf", placeholder.Text);
        Assert.Contains("file-aware analysis tool", placeholder.Text);
        Assert.Contains("fileId=file-1", placeholder.Text);
        Assert.DoesNotContain("s3Key", placeholder.Text);
        Assert.Contains("Content is not included", placeholder.Text);
    }

    [Fact]
    public void AttachFile_TextFile_DoesNotInlineContent()
    {
        var message = new ChatMessage(ChatRole.User, "总结这个文件");

        AgentMessageAdapter.AttachFile(message, CreateAsset("notes.txt", "text/plain", 11));

        TextContent inlined = Assert.Single(
            message.Contents.OfType<TextContent>(), content => content.Text.Contains("[File:"));
        Assert.StartsWith("[File: notes.txt]", inlined.Text);
        Assert.Contains("fileId=file-1", inlined.Text);
        Assert.DoesNotContain("hello notes", inlined.Text);
    }

    [Fact]
    public void CreateUser_AttachedFiles_UsesMetadataOnly()
    {
        ChatMessage message = AgentMessageAdapter.CreateUser(
            "总结附件",
            [CreateAsset("notes.md", "text/markdown", 1024)]);

        Assert.Empty(message.Contents.OfType<DataContent>());
        TextContent descriptor = Assert.Single(
            message.Contents.OfType<TextContent>(),
            content => content.Text.Contains("[File:", StringComparison.Ordinal));
        Assert.Contains("fileId=file-1", descriptor.Text);
        Assert.Contains("read_file", descriptor.Text);
        Assert.Equal(1, descriptor.Text.Split("file-1").Length - 1);
        Assert.DoesNotContain("create_file_transfer_url", descriptor.Text);
        Assert.DoesNotContain("#", descriptor.Text);
    }

    [Fact]
    public void CreateUser_MultimodalImage_AddsInlineDataContent()
    {
        FileAsset asset = CreateAsset("chart.png", "image/png", 2);
        ChatMessage message = AgentMessageAdapter.CreateUser(
            "Describe this image",
            [asset],
            [new FileAssetContent { Asset = asset, Data = [0x89, 0x50] }]);

        DataContent image = Assert.Single(message.Contents.OfType<DataContent>());
        Assert.Equal("image/png", image.MediaType);
        Assert.Equal("chart.png", image.Name);
        TextContent descriptor = Assert.Single(
            message.Contents.OfType<TextContent>(),
            content => content.Text.Contains("[File:", StringComparison.Ordinal));
        Assert.Contains("Image content is attached", descriptor.Text);
        Assert.DoesNotContain("Content is not included", descriptor.Text);
    }

    [Fact]
    public void AttachFile_TextOnlyModel_ImageGetsHonestNoticeInsteadOfToolSalvage()
    {
        var message = new ChatMessage(ChatRole.User, "看图");

        AgentMessageAdapter.AttachFile(message, CreateAsset("picture.jpg", "image/jpeg", 5), inlineContent: null, textOnlyModel: true);

        Assert.Empty(message.Contents.OfType<DataContent>());
        TextContent descriptor = Assert.Single(
            message.Contents.OfType<TextContent>(), content => content.Text.Contains("[File:"));
        Assert.Contains("text-only", descriptor.Text);
        Assert.Contains("was not sent to the model", descriptor.Text);
        Assert.Contains("Content is not included", descriptor.Text);
    }

    [Fact]
    public void CreateUser_TextOnlyModel_ImageNotInlinedWithHonestNotice()
    {
        ChatMessage message = AgentMessageAdapter.CreateUser(
            "看图",
            [CreateAsset("picture.png", "image/png", 2)],
            inlineImages: null,
            textOnlyModel: true);

        Assert.Empty(message.Contents.OfType<DataContent>());
        TextContent descriptor = Assert.Single(
            message.Contents.OfType<TextContent>(),
            content => content.Text.Contains("[File:", StringComparison.Ordinal));
        Assert.Contains("text-only", descriptor.Text);
        Assert.Contains("was not sent to the model", descriptor.Text);
    }

    [Fact]
    public void CreateUser_TextOnlyModel_NonImageFilesKeepToolInstruction()
    {
        ChatMessage message = AgentMessageAdapter.CreateUser(
            "总结附件",
            [CreateAsset("notes.txt", "text/plain", 11)],
            inlineImages: null,
            textOnlyModel: true);

        TextContent descriptor = Assert.Single(
            message.Contents.OfType<TextContent>(),
            content => content.Text.Contains("[File:", StringComparison.Ordinal));
        Assert.Contains("read_file", descriptor.Text);
        Assert.DoesNotContain("text-only", descriptor.Text);
    }

    [Fact]
    public void CreateUser_MultimodalModel_ImageInstructionsUnchangedByTextOnlyFlag()
    {
        FileAsset asset = CreateAsset("chart.png", "image/png", 2);
        ChatMessage message = AgentMessageAdapter.CreateUser(
            "Describe this image",
            [asset],
            [new FileAssetContent { Asset = asset, Data = [0x89, 0x50] }],
            textOnlyModel: false);

        DataContent image = Assert.Single(message.Contents.OfType<DataContent>());
        Assert.Equal("image/png", image.MediaType);
        TextContent descriptor = Assert.Single(
            message.Contents.OfType<TextContent>(),
            content => content.Text.Contains("[File:", StringComparison.Ordinal));
        Assert.Contains("Image content is attached", descriptor.Text);
        Assert.DoesNotContain("text-only", descriptor.Text);
    }

    private static FileAsset CreateAsset(string fileName, string mediaType, long length) => new()
    {
        FileId = "file-1",
        TenantId = "tenant-1",
        OwnerUserId = "user-1",
        FileName = fileName,
        MediaType = mediaType,
        Length = length,
        Sha256 = "hash",
        ObjectKey = "files/tenant-1/file-1",
        Source = FileAssetSource.UserUpload,
        State = FileAssetState.Ready,
        CreatedAt = DateTimeOffset.UtcNow
    };
}
