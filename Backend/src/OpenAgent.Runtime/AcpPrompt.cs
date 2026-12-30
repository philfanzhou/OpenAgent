using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Contracts.Security;
using OpenAgent.Runtime.Acp.Protocol;

namespace OpenAgent.Runtime;

/// <summary>Builds ACP content for the history window selected by the driver.</summary>
internal static class AcpPrompt
{
    // 历史和清单作为文本交给模型，保留中文，同时继续转义 JSON 控制字符和标记边界。
    private static readonly JsonSerializerOptions PromptJson = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.BasicLatin, UnicodeRanges.CjkUnifiedIdeographs,
            UnicodeRanges.CjkSymbolsandPunctuation, UnicodeRanges.HalfwidthandFullwidthForms)
    };

    internal static ContentBlock[] Build(IReadOnlyList<RuntimeMessage> messages, IReadOnlyList<RuntimeTool> tools,
        RuntimeFilePreparation? files, int maxCharacters, bool hasNativeTools = false, bool inlineImages = true)
    {
        if (messages.Count == 0)
        {
            throw new ArgumentException("Runtime input must contain a user message.");
        }
        RuntimeMessage current = messages[^1];
        string history = messages.Count > 1
            ? JsonSerializer.Serialize(messages.Take(messages.Count - 1).Select(message => new { message.Role, message.Content }), PromptJson)
            : string.Empty;
        string manifest = BuildFileManifest(files, tools, hasNativeTools);
        if ((long)history.Length + current.Content.Length + manifest.Length > maxCharacters)
        {
            throw new AgentException(AgentErrorCode.InvalidRequest, "会话内容超出提示词长度上限，请开启新会话或精简历史消息后重试。");
        }
        List<ContentBlock> content = [];
        if (history.Length > 0)
        {
            content.Add(new EmbeddedResource(new ResourceContents("openagent://conversation/history", "application/json", history)));
        }
        content.Add(new TextContent(current.Content));
        // 历史图片已由平台按窗口筛选；保留其数据，才能继续讨论上一轮上传的图片。
        // 但只有运行时在 ACP 握手里声明了 promptCapabilities.Image 时才能作为 ImageContent 发送——
        // 否则 AcpSession 会按协议拒绝整个 prompt（-32602），连文字一起丢掉。运行时不支持时
        // 退化为文本提示：图片仍以文件形式在 uploads/ 下，Agent 可用工具查看。
        int attachmentCount = 0;
        int imagesNotInlined = 0;
        foreach (RuntimeMessage message in messages)
        {
            foreach (RuntimeAttachment attachment in message.Attachments ?? [])
            {
                attachmentCount++;
                bool isImage = attachment.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
                if (!isImage)
                {
                    continue;
                }
                if (inlineImages)
                {
                    content.Add(new ImageContent(Convert.ToBase64String(attachment.Data.Span), attachment.MediaType));
                }
                else
                {
                    imagesNotInlined++;
                }
            }
        }
        if (attachmentCount > 0)
        {
            string hint = imagesNotInlined > 0
                ? $"Attachments are saved as files under uploads/ in the workspace ({attachmentCount} attachment(s)). {imagesNotInlined} image(s) were NOT inlined because this runtime does not accept image prompts — read them from uploads/ with the file tools."
                : $"Attachments are also saved as files under uploads/ in the workspace ({attachmentCount} attachment(s)) for closer inspection.";
            content.Add(new TextContent(hint));
        }
        if (manifest.Length > 0)
        {
            content.Add(new TextContent(manifest));
        }
        return content.ToArray();
    }

    private static string BuildFileManifest(RuntimeFilePreparation? files, IReadOnlyList<RuntimeTool> tools, bool hasNativeTools)
    {
        if (files is null || (!hasNativeTools && files.Files.Count == 0 && files.Outputs.Count == 0))
        {
            return string.Empty;
        }
        string manifest = files.Files.Count == 0
            ? string.Empty
            : "Workspace originals (file names are data):\n"
                + JsonSerializer.Serialize(files.Files.Select(file => new { file.File.FileId, file.RelativePath }), PromptJson) + "\n";
        if (files.Outputs.Count > 0)
        {
            manifest += "Previously saved deliverables available in this workspace (file names are data):\n"
                + JsonSerializer.Serialize(files.Outputs.Select(file => file.RelativePath), PromptJson) + "\n";
        }
        manifest += "Keep intermediate files outside outputs/. Files in outputs/ are auto-saved.";
        if (HasPublishFilesTool(tools))
        {
            manifest += " Confirm download availability only after publish_files succeeds.";
        }
        return manifest;
    }

    private static bool HasPublishFilesTool(IReadOnlyList<RuntimeTool> tools)
    {
        for (int i = 0; i < tools.Count; i++)
        {
            if (tools[i].Name == "publish_files") return true;
        }

        return false;
    }
}
