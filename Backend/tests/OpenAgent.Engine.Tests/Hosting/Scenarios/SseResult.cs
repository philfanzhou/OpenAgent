using System.Net;
using System.Text.Json;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>一次流式请求的完整响应：状态码、原始正文与解析后的 SSE 帧。</summary>
internal sealed record SseResult(
    HttpStatusCode StatusCode,
    string Body,
    IReadOnlyList<(string Event, JsonElement Data)> Frames)
{
    internal IEnumerable<string> Events => Frames.Select(frame => frame.Event);

    internal bool Has(string eventName) => Frames.Any(frame => frame.Event == eventName);

    /// <summary>取唯一一帧指定事件的数据；缺失或重复均使断言失败。</summary>
    internal JsonElement Single(string eventName) => Assert.Single(Frames, frame => frame.Event == eventName).Data;

    internal IReadOnlyList<JsonElement> All(string eventName) =>
        Frames.Where(frame => frame.Event == eventName).Select(frame => frame.Data).ToArray();

    /// <summary>拼接全部 content 帧的文本，即本轮回复正文。</summary>
    internal string Text => string.Concat(All("content").Select(data => data.GetProperty("content").GetString()));
}
