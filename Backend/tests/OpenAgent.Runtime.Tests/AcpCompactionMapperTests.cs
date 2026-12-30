using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Requests;
using OpenAgent.Runtime.Acp.Protocol;
using Xunit;

namespace OpenAgent.Runtime.Tests;

public sealed class AcpCompactionMapperTests
{
    [Fact]
    public void Map_ChunksReplacementAndClearing_FollowsAcpPatchSemantics()
    {
        AcpEventMapper mapper = new(sessionId: "native-1");
        ContextSummary Read(SessionUpdate update) => Assert.Single(mapper.Map(update)).Compaction!;
        ContextSummary started = Read(new CompactionUpdate("c1", "in_progress"));
        Assert.Equal("InProgress", started.Status);
        Assert.Equal("first", Read(new CompactionSummaryChunk("c1", new TextContent("first"))).Summary);
        Assert.Equal("first second", Read(new CompactionSummaryChunk("c1", new TextContent(" second"))).Summary);
        ContextSummary complete = Read(new CompactionUpdate("c1", "completed")
        {
            Summary = new ContentBlock[] { new TextContent("replacement") }
        });
        Assert.Equal("Succeeded", complete.Status);
        Assert.Equal("replacement", complete.Summary);
        Assert.Equal(started.CompressionId, complete.CompressionId);
        Assert.Equal("native-1", complete.RuntimeSessionId);
        Assert.True(complete.IsRuntimeEvent);
        Assert.Empty(complete.CompactedMessages);
        Assert.Equal("replacement", Read(new CompactionUpdate("c1", "completed")).Summary);
        Assert.Null(Read(new CompactionUpdate("c1", "completed") { Summary = Optional<ContentBlock[]>.Null }).Summary);
        Assert.Equal("after clear", Read(new CompactionSummaryChunk("c1", new TextContent("after clear"))).Summary);
        Assert.Null(Read(new CompactionUpdate("c1", "completed") { Summary = Array.Empty<ContentBlock>() }).Summary);
    }

    [Fact]
    public void Map_SummaryReplacementWithMixedBlocks_ConcatenatesOnlyTextBlocks()
    {
        AcpEventMapper mapper = new(sessionId: "s");
        ContextSummary result = Assert.Single(mapper.Map(new CompactionUpdate("c1", "completed")
        {
            Summary = new ContentBlock[]
            {
                new TextContent("a"),
                new ImageContent("aGVsbG8=", "image/png"),
                new EmbeddedResource(new ResourceContents("uri", "text/plain", "embedded")),
                new TextContent("b")
            }
        })).Compaction!;

        Assert.Equal("ab", result.Summary);
        Assert.Equal("Succeeded", result.Status);
    }

    [Fact]
    public void Map_SessionScopedIdsAndFailures_DoNotLeakProviderErrors()
    {
        CompactionUpdate failed = new("same-id", "failed") { Error = "api-key=must-not-leak" };
        ContextSummary first = Assert.Single(new AcpEventMapper(sessionId: "one").Map(failed)).Compaction!;
        ContextSummary second = Assert.Single(new AcpEventMapper(sessionId: "two").Map(failed)).Compaction!;
        Assert.NotEqual(first.CompressionId, second.CompressionId);
        Assert.DoesNotContain("must-not-leak", first.Error);
        Assert.Equal("Failed", first.Status);
    }
    [Fact]
    public void PairsAdjacentObservationsOncePerNativeAttempt()
    {
        AcpEventMapper mapper = new(sessionId: "s", modelId: "a");
        ContextSummary Next(SessionUpdate update) => Assert.Single(mapper.Map(update)).Compaction!;
        Assert.Empty(mapper.Map(new UsageUpdate(12000, 32000)));
        ContextSummary start = Next(new CompactionUpdate("one", "in_progress"));
        Next(new CompactionSummaryChunk("one", new TextContent("summary")));
        Assert.Null(Next(new CompactionUpdate("one", "completed")).WindowAfter);
        ContextSummary final = Next(new UsageUpdate(4000, 32000));
        Assert.Equal(start.CompressionId, final.CompressionId);
        Assert.Equal("a", final.ModelId);
        Assert.Equal(12000, final.WindowBefore!.Used);
        Assert.Equal(4000, final.WindowAfter!.Used);
        Assert.True(final.WindowBeforeAt <= final.WindowAfterAt);
        Assert.Equal("Succeeded", Next(new CompactionUpdate("one", "in_progress")).Status);
        Assert.Equal(4000, Next(new CompactionUpdate("two", "in_progress")).WindowBefore!.Used);
        Next(new CompactionUpdate("two", "completed"));
        Assert.Empty(mapper.Map(new UsageUpdate(999, 64000)));
        Assert.Null(Next(new CompactionUpdate("two", "completed")).WindowAfter);
        AcpEventMapper changed = new(sessionId: "s", modelId: "b");
        Assert.Null(Assert.Single(changed.Map(new CompactionUpdate("three", "in_progress"))).Compaction!.WindowBefore);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cancelled")]
    [InlineData("in_progress")]
    public void NonSuccessAndMissingLimitsDoNotProduceSavings(string status)
    {
        AcpEventMapper mapper = new(sessionId: "s", modelId: "a");
        Assert.Empty(mapper.Map(new UsageUpdate(5, 0)));
        Assert.Null(Assert.Single(mapper.Map(new CompactionUpdate("x", "in_progress"))).Compaction!.WindowBefore);
        Assert.Null(Assert.Single(mapper.Map(new CompactionUpdate("x", status))).Compaction!.WindowAfter);
        Assert.Empty(mapper.Map(new UsageUpdate(1, 32)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ContentOrToolDuringCompactionBreaksPair(bool tool)
    {
        AcpEventMapper mapper = new(sessionId: "s", modelId: "a");
        Assert.Empty(mapper.Map(new UsageUpdate(12000, 32000)));
        Assert.Single(mapper.Map(new CompactionUpdate("one", "in_progress")));
        SessionUpdate interruption = tool
            ? new ToolCall("id", "tool")
            : new AgentMessageChunk(new TextContent("new content"));
        Assert.Single(mapper.Map(interruption));
        Assert.Single(mapper.Map(new CompactionUpdate("one", "completed")));
        Assert.Empty(mapper.Map(new UsageUpdate(4000, 32000)));
    }
}
