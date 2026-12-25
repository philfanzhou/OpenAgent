using System.Text.Json;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>场景共用的脚本模型台词：只读取请求里已有的工具结果，不替被测系统计算任何结果。</summary>
internal static class ScenarioScripts
{
    /// <summary>任何请求都只回复固定文本，不调用工具。</summary>
    internal static Func<ModelCall, Task> Saying(string text) => call => call.TextAsync(text);

    /// <summary>第一步调用平台 get_current_user_profile，拿到结果后给出固定回复。</summary>
    internal static Task ProfileThenReply(ModelCall call) =>
        call.ToolResults.Length == 0
            ? call.CallAsync(call.Tool("get_current_user_profile"), new { })
            : call.TextAsync("profile-checked");

    /// <summary>把工具结果文本原样交给脚本；不解析、不改写其中数值。</summary>
    internal static string ToolText(JsonElement toolMessage)
    {
        JsonElement content = toolMessage.GetProperty("content");
        return content.ValueKind == JsonValueKind.String
            ? content.GetString() ?? string.Empty
            : string.Join("\n", content.EnumerateArray()
                .Where(part => part.TryGetProperty("text", out JsonElement text) && text.ValueKind == JsonValueKind.String)
                .Select(part => part.GetProperty("text").GetString()));
    }

    /// <summary>把两段工具输出原样装进一个 JSON 对象，作为报表脚本的标准输入；不解析、不改写其中数值。</summary>
    internal static string ScriptInput(string orders, string policy) =>
        JsonSerializer.Serialize(new { orders, policy });
}
