using OpenAgent.Engine.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Engine.Host.Streaming;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public class AgentStreamWriterTests
{
    [Fact]
    public async Task WriteSseStreamAsync_TerminalUsage_WritesItOnlyInDoneEvent()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        TokenUsage usage = new()
        {
            PromptTokens = 21,
            CompletionTokens = 8,
            TotalTokens = 29,
            CachedInputTokens = 5,
            ReasoningTokens = 3
        };

        await AgentStreamWriter.WriteSseStreamAsync(
            context,
            Events(usage, "provider-model"),
            "trace-1",
            "conversation-1",
            NullLogger.Instance,
            CancellationToken.None);

        string payload = await ReadBodyAsync(context);
        Assert.DoesNotContain("event: usage", payload, StringComparison.Ordinal);
        Assert.Contains("event: done", payload, StringComparison.Ordinal);
        Assert.Contains(
            "\"usage\":{\"promptTokens\":21,\"completionTokens\":8,\"totalTokens\":29,\"cachedInputTokens\":5,\"reasoningTokens\":3}",
            payload,
            StringComparison.Ordinal);
        Assert.Contains("\"modelId\":\"provider-model\"", payload, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Cancelled")]
    public async Task WriteSseStreamAsync_MissingUsage_WritesExplicitNullInDoneEvent(string? status)
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        await AgentStreamWriter.WriteSseStreamAsync(
            context,
            Events(usage: null, "provider-model"),
            "trace-1",
            "conversation-1",
            NullLogger.Instance,
            CancellationToken.None, () => status, "turn-1");

        string payload = await ReadBodyAsync(context);
        string line = Assert.Single(payload.Split('\n'), line => line.Contains("\"done\":true", StringComparison.Ordinal));
        using var json = System.Text.Json.JsonDocument.Parse(line["data:".Length..]);
        var done = json.RootElement;
        Assert.Equal("turn-1", done.GetProperty("turnId").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, done.GetProperty("usage").ValueKind);
        if (status != null) Assert.Equal(status, done.GetProperty("status").GetString());
        Assert.Contains("\"contextWindow\":{\"used\":12000,\"size\":32000,\"source\":\"acp.usage_update\"}", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteSseStreamAsync_ToolResult_WritesEventWithCallIdAndContent()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        await AgentStreamWriter.WriteSseStreamAsync(
            context,
            ToolResultEvents(),
            "trace-1",
            "conversation-1",
            NullLogger.Instance,
            CancellationToken.None);

        string payload = await ReadBodyAsync(context);
        Assert.Contains("event: runtime", payload, StringComparison.Ordinal);
        Assert.Contains("\"agentVersion\":\"1.2.3\"", payload, StringComparison.Ordinal);
        Assert.Contains("event: compaction", payload, StringComparison.Ordinal);
        Assert.Contains("\"runtimeCompactionId\":\"compact-1\"", payload, StringComparison.Ordinal);
        Assert.Contains("event: tool_result", payload, StringComparison.Ordinal);
        Assert.Contains("\"toolCallId\":\"call-1\"", payload, StringComparison.Ordinal);
        Assert.Contains("\"content\":\"sunny\"", payload, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteSseStreamAsync_PreStreamRejection_DoesNotCommitSseOrConversation()
    {
        DefaultHttpContext context = new();
        context.Response.Body = new MemoryStream();
        await Assert.ThrowsAsync<OpenAgent.Contracts.Runtime.RuntimeAdmissionException>(() => AgentStreamWriter.WriteSseStreamAsync(
            context, Rejected(), "trace", "conversation", NullLogger.Instance, default));
        Assert.Equal(0, context.Response.Body.Length);
        Assert.Null(context.Response.ContentType);
    }

    [Fact]
    public async Task WriteSseStreamAsync_QueueStatus_WritesAdditionalEventWithoutContent()
    {
        DefaultHttpContext context = new();
        context.Response.Body = new MemoryStream();
        await AgentStreamWriter.WriteSseStreamAsync(context, Status(), "trace", "conversation", NullLogger.Instance, default);
        string body = await ReadBodyAsync(context);
        Assert.Contains("event: execution_status", body);
        Assert.Contains("\"status\":\"queued\"", body);
        Assert.Contains("\"status\":\"started\"", body);
        Assert.Contains("\"queueMilliseconds\":42", body);
        Assert.DoesNotContain("event: content", body);
    }

    [Fact]
    public async Task WriteSseStreamAsync_TitleUpdated_WritesEventWithTitle()
    {
        DefaultHttpContext context = new();
        context.Response.Body = new MemoryStream();
        await AgentStreamWriter.WriteSseStreamAsync(context, TitleEvents(), "trace", "conversation", NullLogger.Instance, default);
        string body = await ReadBodyAsync(context);
        Assert.Contains("event: title_updated", body);
        Assert.Contains("\"title\":\"Credential refresh tokens\"", body);
        Assert.DoesNotContain("event: content", body);
    }

    [Fact]
    public async Task WriteSseStreamAsync_LargeUnicodeAndHtmlPayload_ProducesExactFrameBoundaries()
    {
        string largeContent = string.Concat(Enumerable.Range(0, 3000).Select(i => $"界🚀<{i}>&\n\"\\"));
        DefaultHttpContext context = new();
        context.Response.Body = new MemoryStream();
        List<AgentStreamEvent> events = [new AgentStreamEvent { Type = AgentStreamEventType.Content, Content = largeContent }];

        await AgentStreamWriter.WriteSseStreamAsync(
            context, events.ToAsyncEnumerable(), "trace-large", "conv-large", NullLogger.Instance, default);

        context.Response.Body.Seek(0, SeekOrigin.Begin);
        string body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        string[] frames = body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, frames.Length);
        Assert.StartsWith("event: conversation\ndata: {", frames[0], StringComparison.Ordinal);
        Assert.StartsWith("event: content\ndata: {", frames[1], StringComparison.Ordinal);
        Assert.StartsWith("event: done\ndata: {", frames[2], StringComparison.Ordinal);
        using System.Text.Json.JsonDocument contentJson = System.Text.Json.JsonDocument.Parse(frames[1]["event: content\ndata: ".Length..]);
        Assert.Equal(largeContent, contentJson.RootElement.GetProperty("content").GetString());
    }

    private static async IAsyncEnumerable<AgentStreamEvent> TitleEvents()
    {
        yield return new AgentStreamEvent { Type = AgentStreamEventType.TitleUpdated, Title = "Credential refresh tokens" };
        await Task.Yield();
    }

    private static async IAsyncEnumerable<AgentStreamEvent> Status()
    {
        yield return new AgentStreamEvent { Type = AgentStreamEventType.ExecutionStatus, Status = "queued" };
        await Task.Yield();
        yield return new AgentStreamEvent { Type = AgentStreamEventType.ExecutionStatus, Status = "started", QueueMilliseconds = 42 };
    }

    private static async IAsyncEnumerable<AgentStreamEvent> Rejected()
    {
        await Task.Yield();
        await Task.FromException(new OpenAgent.Contracts.Runtime.RuntimeAdmissionException(AgentErrorCode.RuntimeQueueFull, "busy", 1));
        yield break;
    }

    private static async IAsyncEnumerable<AgentStreamEvent> ToolResultEvents()
    {
        yield return new AgentStreamEvent
        {
            Type = AgentStreamEventType.RuntimeStarted,
            Runtime = new("OpenCode", "saved-runtime", "Local runtime", "opencode", "1.2.3")
        };
        yield return new AgentStreamEvent
        {
            Type = AgentStreamEventType.Compaction,
            Compaction = new ContextSummary
            {
                CompressionId = "audit-1", Strategy = "runtime", Trigger = "Runtime", Status = "Succeeded",
                IsRuntimeEvent = true, RuntimeCompactionId = "compact-1", Summary = "retained"
            }
        };
        yield return new AgentStreamEvent
        {
            Type = AgentStreamEventType.ToolResult,
            ToolCallId = "call-1",
            Content = "sunny"
        };
        await Task.Yield();
    }

    private static async IAsyncEnumerable<AgentStreamEvent> Events(
        TokenUsage? usage,
        string modelId)
    {
        yield return new AgentStreamEvent
        {
            Type = AgentStreamEventType.Content,
            Content = "hello"
        };
        await Task.Yield();
        yield return new AgentStreamEvent
        {
            Type = AgentStreamEventType.Usage,
            Usage = usage,
            ContextWindow = new(12000, 32000, "acp.usage_update"),
            ModelId = modelId
        };
    }

    private static async Task<string> ReadBodyAsync(HttpContext context)
    {
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        return await new StreamReader(context.Response.Body).ReadToEndAsync();
    }
}
