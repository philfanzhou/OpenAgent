using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Files;

namespace OpenAgent.Application.Mapping;

internal static class AgentMessageAdapter
{
    private const string UserRole = "user";
    private const string AssistantRole = "assistant";
    private const string ToolRole = "tool";
    private const string SummaryRole = "summary";

    internal static ChatMessage CreateUser(
        string input,
        IReadOnlyList<FileAsset> files,
        IReadOnlyList<FileAssetContent>? inlineImages = null,
        bool textOnlyModel = false)
    {
        ChatMessage message = new(Microsoft.Extensions.AI.ChatRole.User, input);
        Dictionary<string, FileAssetContent> images = (inlineImages ?? [])
            .ToDictionary(item => item.Asset.FileId, StringComparer.Ordinal);
        AddFiles(message, files, images, textOnlyModel);
        return message;
    }

    internal static ChatMessage? FromStored(ConversationMessage message)
    {
        Microsoft.Extensions.AI.ChatRole? role = MapRole(message);
        if (role == null)
        {
            return null;
        }

        if (ShouldSkipStored(message, role.Value))
        {
            return null;
        }

        return BuildContents(message, role.Value);
    }

    /// <summary>Maps a stored role name to the provider chat role.</summary>
    private static Microsoft.Extensions.AI.ChatRole? MapRole(ConversationMessage message)
    {
        return message.Role.ToLowerInvariant() switch
        {
            UserRole => Microsoft.Extensions.AI.ChatRole.User,
            AssistantRole => Microsoft.Extensions.AI.ChatRole.Assistant,
            ToolRole => Microsoft.Extensions.AI.ChatRole.Tool,
            SummaryRole => Microsoft.Extensions.AI.ChatRole.Assistant,
            _ => null
        };
    }

    /// <summary>Tells whether a stored message cannot form a valid request message.</summary>
    private static bool ShouldSkipStored(
        ConversationMessage message,
        Microsoft.Extensions.AI.ChatRole role)
    {
        // 空 user/summary 行在 wire 上只能序列化为 content:""（部分网关拒绝）；
        // 缺失 CallId 的 tool 行会被 provider 映射整条丢弃并破坏 tool_calls 配对。
        // 两者都无法构成有效请求消息，加载时直接跳过。
        if (string.IsNullOrWhiteSpace(message.Content)
            && (role == Microsoft.Extensions.AI.ChatRole.User
                || string.Equals(message.Role, SummaryRole, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        if (role == Microsoft.Extensions.AI.ChatRole.Tool
            && string.IsNullOrWhiteSpace(message.ToolCallId))
        {
            return true;
        }

        return false;
    }

    /// <summary>Builds the provider chat message for a stored message.</summary>
    private static ChatMessage? BuildContents(
        ConversationMessage message,
        Microsoft.Extensions.AI.ChatRole role)
    {
        string content = string.Equals(
            message.Role,
            SummaryRole,
            StringComparison.OrdinalIgnoreCase)
                ? $"[Conversation summary]\n{message.Content}"
                : message.Content;
        var contents = new List<AIContent>();
        if (!string.IsNullOrEmpty(content))
        {
            contents.Add(new TextContent(content));
        }

        var chatMessage = new ChatMessage(role, contents);
        if (role == Microsoft.Extensions.AI.ChatRole.Tool
            && !string.IsNullOrEmpty(message.ToolCallId))
        {
            chatMessage.Contents.Clear();
            chatMessage.Contents.Add(new FunctionResultContent(
                message.ToolCallId,
                message.Content));
        }
        else if (role == Microsoft.Extensions.AI.ChatRole.Assistant
            && !string.IsNullOrEmpty(message.ToolCallId)
            && !string.IsNullOrEmpty(message.ToolName))
        {
            IDictionary<string, object?>? arguments = ParseArguments(
                message.Metadata?.ToolArguments);
            chatMessage.Contents.Add(new FunctionCallContent(
                message.ToolCallId,
                message.ToolName,
                arguments));
        }
        else if (role == Microsoft.Extensions.AI.ChatRole.Assistant
            && string.IsNullOrWhiteSpace(content))
        {
            // 中止/失败时可能存储正文为空、仅含 reasoning 元数据的 assistant 消息；
            // 空正文的 assistant 消息会让部分模型拒绝续接请求，加载历史时跳过。
            return null;
        }

        if (role == Microsoft.Extensions.AI.ChatRole.Assistant
            && message.Metadata?.Reasoning is string reasoning
            && !string.IsNullOrWhiteSpace(reasoning))
        {
            chatMessage.Contents.Add(new TextReasoningContent(reasoning));
        }

        return chatMessage;
    }

    internal static IEnumerable<ConversationMessage> ToStored(
        IEnumerable<ChatMessage> messages,
        ref int nextSequence)
    {
        var result = new List<ConversationMessage>();
        var toolNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (ChatMessage message in messages)
        {
            bool isSummary = message.AdditionalProperties?.TryGetValue(
                "openagent:compaction-summary",
                out object? summaryValue) == true
                && summaryValue is true;
            string? role;
            if (isSummary)
            {
                role = SummaryRole;
            }
            else if (message.Role == Microsoft.Extensions.AI.ChatRole.User)
            {
                role = UserRole;
            }
            else if (message.Role == Microsoft.Extensions.AI.ChatRole.Assistant)
            {
                role = AssistantRole;
            }
            else if (message.Role == Microsoft.Extensions.AI.ChatRole.Tool)
            {
                role = ToolRole;
            }
            else
            {
                role = null;
            }
            if (role == null)
            {
                continue;
            }

            List<FunctionCallContent> calls = message.Contents
                .OfType<FunctionCallContent>()
                .ToList();
            List<FunctionResultContent> functionResults = message.Contents
                .OfType<FunctionResultContent>()
                .ToList();
            string text = message.Text ?? string.Empty;
            string reasoning = string.Concat(message.Contents
                .OfType<TextReasoningContent>()
                .Select(content => content.Text));

            if (!string.IsNullOrEmpty(text)
                || !string.IsNullOrEmpty(reasoning)
                || (calls.Count == 0 && functionResults.Count == 0))
            {
                FunctionCallContent? firstCall = calls.FirstOrDefault();
                if (firstCall != null && !string.IsNullOrWhiteSpace(firstCall.CallId))
                {
                    toolNames[firstCall.CallId] = firstCall.Name;
                }
                result.Add(CreateStored(
                    nextSequence++,
                    role,
                    text,
                    firstCall?.CallId,
                    firstCall?.Name,
                    CreateMessageMetadata(firstCall, reasoning)));
            }

            // 若 text 或 reasoning 非空，第一个 tool_call 已随上面的消息一并存储，需跳过；
            // 仅当两者都为空（纯 tool_call 消息）时才全部展开，避免重复存储同一调用。
            foreach (FunctionCallContent call in calls.Skip(
                string.IsNullOrEmpty(text) && string.IsNullOrEmpty(reasoning) ? 0 : 1))
            {
                if (!string.IsNullOrWhiteSpace(call.CallId))
                {
                    toolNames[call.CallId] = call.Name;
                }
                result.Add(CreateStored(
                    nextSequence++,
                    AssistantRole,
                    string.Empty,
                    call.CallId,
                    call.Name,
                    CreateToolMetadata(call)));
            }

            foreach (FunctionResultContent functionResult in functionResults)
            {
                string? toolName = string.IsNullOrWhiteSpace(functionResult.CallId)
                    ? null
                    : toolNames.GetValueOrDefault(functionResult.CallId);
                result.Add(CreateStored(
                    nextSequence++,
                    ToolRole,
                    // MCP 多内容块结果是 AIContent 集合：直接 ToString 只剩类型名，
                    // 持久化后下一轮会原样回喂模型，触发空参重试循环。
                    ToolResultText.Render(functionResult.Result) ?? string.Empty,
                    functionResult.CallId,
                    toolName,
                    metadata: null));
            }
        }

        return result;
    }

    internal static ConversationMessageMetadata? BuildFileMetadata(
        IReadOnlyList<FileAsset> files)
    {
        if (files.Count == 0)
        {
            return null;
        }

        return new ConversationMessageMetadata
        {
            Files = files.Select(file => new MessageFileMetadata(
                file.FileId,
                file.FileName,
                file.MediaType,
                file.Length,
                file.ObjectKey)).ToList()
        };
    }

    internal static ConversationMessage AssociateFiles(
        ConversationMessage message,
        IReadOnlyList<FileAsset> files)
    {
        if (files.Count == 0)
        {
            return message;
        }

        // 与旧字典行为一致：附件清单整体替换，其余元数据字段原样保留。
        ConversationMessageMetadata fileMetadata = BuildFileMetadata(files)!;
        ConversationMessageMetadata metadata = message.Metadata == null
            ? new ConversationMessageMetadata()
            : new ConversationMessageMetadata
            {
                ContextWindow = message.Metadata.ContextWindow,
                LlmProfileId = message.Metadata.LlmProfileId,
                Reasoning = message.Metadata.Reasoning,
                ExecutionStatus = message.Metadata.ExecutionStatus,
                Error = message.Metadata.Error,
                ToolArguments = message.Metadata.ToolArguments,
                Extensions = message.Metadata.Extensions == null
                    ? null
                    : new Dictionary<string, string>(message.Metadata.Extensions, StringComparer.Ordinal)
            };
        metadata.Files = fileMetadata.Files;
        return message with
        {
            Metadata = metadata,
            FileIds = message.FileIds
                .Concat(files.Select(file => file.FileId))
                .Distinct(StringComparer.Ordinal)
                .ToArray()
        };
    }

    private static ConversationMessage CreateStored(
        int sequence,
        string role,
        string content,
        string? toolCallId,
        string? toolName,
        ConversationMessageMetadata? metadata) =>
        new()
        {
            MessageId = Guid.NewGuid().ToString("N"),
            Sequence = sequence,
            Role = role,
            Content = content,
            ToolCallId = toolCallId,
            ToolName = toolName,
            Timestamp = DateTimeOffset.UtcNow,
            Metadata = metadata
        };

    private static ConversationMessageMetadata? CreateToolMetadata(
        FunctionCallContent? call) =>
        call == null
            ? null
            : new ConversationMessageMetadata
            {
                ToolArguments = JsonSerializer.Serialize(
                    call.Arguments ?? new Dictionary<string, object?>())
            };

    private static ConversationMessageMetadata? CreateMessageMetadata(
        FunctionCallContent? call,
        string reasoning)
    {
        ConversationMessageMetadata? metadata = CreateToolMetadata(call);
        if (string.IsNullOrEmpty(reasoning))
        {
            return metadata;
        }

        metadata ??= new ConversationMessageMetadata();
        metadata.Reasoning = reasoning;
        return metadata;
    }

    private static IDictionary<string, object?>? ParseArguments(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, object?>>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void AddFiles(
        ChatMessage chatMessage,
        IReadOnlyList<FileAsset> files,
        IReadOnlyDictionary<string, FileAssetContent> inlineImages,
        bool textOnlyModel)
    {
        foreach (FileAsset file in files)
        {
            AttachFile(chatMessage, file, inlineImages.GetValueOrDefault(file.FileId), textOnlyModel);
        }
    }

    /// <summary>Attach file metadata and optionally inline a permitted image.</summary>
    internal static void AttachFile(
        ChatMessage chatMessage,
        FileAsset file,
        FileAssetContent? inlineContent = null,
        bool textOnlyModel = false)
    {
        string descriptor =
            $"[File: {file.FileName}] fileId={file.FileId} "
            + $"({file.MediaType}, {file.Length} bytes)";
        string instruction = inlineContent != null
            ? "Image content is attached for visual analysis."
            : textOnlyModel && IsImageFile(file.MediaType)
                // 文本模式连接收到图片：如实告知"图片没有发给模型"，而不是引导模型
                // 用工具兜底——否则模型会自我脑补"我不支持图像输入"并保存文件让用户下载。
                ? "The image content was not sent to the model because the current model connection is configured as text-only. Do not claim to have seen it. If the user needs the model to analyze this image, suggest switching to a multimodal model connection."
                : IsTextFile(file.MediaType)
                    ? $"Use the read_file tool with fileId=\"{file.FileId}\" when you need to inspect it."
                    : $"Use a file-aware analysis tool with fileId=\"{file.FileId}\" when you need to inspect it.";
        instruction += $" If an external MCP tool requires a file URL, use create_file_transfer_url with fileId=\"{file.FileId}\" immediately before calling that tool; if you instead share that URL with the user as a download link, tell them when it expires.";
        chatMessage.Contents.Add(new TextContent(
            $"{descriptor}. {(inlineContent == null ? "Content is not included in this message. " : string.Empty)}"
            + instruction));
        if (inlineContent != null)
        {
            chatMessage.Contents.Add(new DataContent(inlineContent.Data, file.MediaType)
            {
                Name = file.FileName
            });
        }
    }

    private static bool IsTextFile(string mediaType) =>
        mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
        || mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase);

    private static bool IsImageFile(string mediaType) =>
        mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

}
