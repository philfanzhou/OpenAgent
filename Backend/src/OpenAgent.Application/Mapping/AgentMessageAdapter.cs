using System.Text;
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
    private static readonly Dictionary<string, FileAssetContent> EmptyInlineImages = new(StringComparer.Ordinal);

    internal static ChatMessage CreateUser(
        string input,
        IReadOnlyList<FileAsset> files,
        IReadOnlyList<FileAssetContent>? inlineImages = null,
        bool textOnlyModel = false)
    {
        ChatMessage message = new(Microsoft.Extensions.AI.ChatRole.User, input);
        Dictionary<string, FileAssetContent> images = inlineImages is { Count: > 0 }
            ? inlineImages.ToDictionary(item => item.Asset.FileId, StringComparer.Ordinal)
            : EmptyInlineImages;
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
        string role = message.Role;
        if (string.Equals(role, UserRole, StringComparison.OrdinalIgnoreCase))
        {
            return Microsoft.Extensions.AI.ChatRole.User;
        }
        if (string.Equals(role, AssistantRole, StringComparison.OrdinalIgnoreCase)
            || string.Equals(role, SummaryRole, StringComparison.OrdinalIgnoreCase))
        {
            return Microsoft.Extensions.AI.ChatRole.Assistant;
        }
        if (string.Equals(role, ToolRole, StringComparison.OrdinalIgnoreCase))
        {
            return Microsoft.Extensions.AI.ChatRole.Tool;
        }
        return null;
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
        if (role == Microsoft.Extensions.AI.ChatRole.Tool)
        {
            return new ChatMessage(role, [new FunctionResultContent(
                message.ToolCallId!,
                message.Content)]);
        }
        if (role == Microsoft.Extensions.AI.ChatRole.Assistant
            && !string.IsNullOrEmpty(message.ToolCallId)
            && !string.IsNullOrEmpty(message.ToolName))
        {
            List<AIContent> contents = new(2);
            if (!string.IsNullOrEmpty(content))
            {
                contents.Add(new TextContent(content));
            }
            IDictionary<string, object?>? arguments = ParseArguments(
                message.Metadata?.ToolArguments);
            contents.Add(new FunctionCallContent(
                message.ToolCallId,
                message.ToolName,
                arguments));
            AppendReasoning(contents, message);
            return new ChatMessage(role, contents);
        }
        if (role == Microsoft.Extensions.AI.ChatRole.Assistant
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
            return new ChatMessage(role,
            [
                new TextContent(content),
                new TextReasoningContent(reasoning)
            ]);
        }
        return string.IsNullOrEmpty(content)
            ? new ChatMessage(role, new List<AIContent>())
            : new ChatMessage(role, content);
    }

    private static void AppendReasoning(List<AIContent> contents, ConversationMessage message)
    {
        if (message.Metadata?.Reasoning is string reasoning
            && !string.IsNullOrWhiteSpace(reasoning))
        {
            contents.Add(new TextReasoningContent(reasoning));
        }
    }

    internal static IEnumerable<ConversationMessage> ToStored(
        IEnumerable<ChatMessage> messages,
        ref int nextSequence)
    {
        var result = new List<ConversationMessage>();
        Dictionary<string, string>? toolNames = null;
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

            List<FunctionCallContent>? calls = null;
            List<FunctionResultContent>? functionResults = null;
            StringBuilder? reasoningBuilder = null;
            for (int index = 0; index < message.Contents.Count; index++)
            {
                AIContent content = message.Contents[index];
                if (content is FunctionCallContent call)
                {
                    calls ??= [];
                    calls.Add(call);
                }
                else if (content is FunctionResultContent functionResult)
                {
                    functionResults ??= [];
                    functionResults.Add(functionResult);
                }
                else if (content is TextReasoningContent reasoningContent)
                {
                    reasoningBuilder ??= new StringBuilder();
                    reasoningBuilder.Append(reasoningContent.Text);
                }
            }

            string text = message.Text ?? string.Empty;
            string reasoning = reasoningBuilder?.ToString() ?? string.Empty;
            if (!string.IsNullOrEmpty(text)
                || !string.IsNullOrEmpty(reasoning)
                || ((calls?.Count ?? 0) == 0 && (functionResults?.Count ?? 0) == 0))
            {
                FunctionCallContent? firstCall = calls is { Count: > 0 } ? calls[0] : null;
                if (firstCall != null && !string.IsNullOrWhiteSpace(firstCall.CallId))
                {
                    toolNames ??= new(StringComparer.Ordinal);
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
            if (calls is not null)
            {
                int start = string.IsNullOrEmpty(text) && string.IsNullOrEmpty(reasoning) ? 0 : 1;
                for (int index = start; index < calls.Count; index++)
                {
                    FunctionCallContent call = calls[index];
                    if (!string.IsNullOrWhiteSpace(call.CallId))
                    {
                        toolNames ??= new(StringComparer.Ordinal);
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
            }

            if (functionResults is not null)
            {
                foreach (FunctionResultContent functionResult in functionResults)
                {
                    string? toolName = string.IsNullOrWhiteSpace(functionResult.CallId)
                        ? null
                        : toolNames?.GetValueOrDefault(functionResult.CallId);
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

        List<MessageFileMetadata> items = new(files.Count);
        for (int index = 0; index < files.Count; index++)
        {
            FileAsset file = files[index];
            items.Add(new MessageFileMetadata(
                file.FileId,
                file.FileName,
                file.MediaType,
                file.Length,
                file.ObjectKey));
        }

        return new ConversationMessageMetadata
        {
            Files = items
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
        HashSet<string> seen = new(StringComparer.Ordinal);
        List<string> fileIds = new(message.FileIds.Count + files.Count);
        foreach (string fileId in message.FileIds)
        {
            if (seen.Add(fileId))
            {
                fileIds.Add(fileId);
            }
        }
        for (int index = 0; index < files.Count; index++)
        {
            string fileId = files[index].FileId;
            if (seen.Add(fileId))
            {
                fileIds.Add(fileId);
            }
        }
        return message with
        {
            Metadata = metadata,
            FileIds = fileIds.ToArray()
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
                ? "Image was not sent to the model (text-only). Do not claim to see it. Suggest a multimodal model for visual analysis."
                : IsTextFile(file.MediaType)
                    ? "Use read_file with this fileId."
                    : "Use a file-aware analysis tool with this fileId.";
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
