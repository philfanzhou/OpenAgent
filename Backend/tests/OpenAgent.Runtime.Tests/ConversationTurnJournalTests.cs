using System.Text.Json;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Runtime.Acp.Protocol;
using OpenAgent.Runtime.OpenCode;
using Xunit;

namespace OpenAgent.Runtime.Tests;

public sealed class ConversationTurnJournalTests
{
    [Theory]
    [InlineData("mcp__filesystem__read_text_file", true)]
    [InlineData("github_create_pull_request_review", true)]
    [InlineData("github_create_secret_review", false)]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456789", false)]
    public void Projection_DistinguishesToolNamesFromCredentials(string name, bool visible)
    {
        var item = TurnStepProjection.Project([], new()
        {
            Type = AgentStreamEventType.ToolCall, ToolCallId = "id", ToolName = name
        });
        Assert.Equal(visible ? name : null, item!.Name);
    }

    [Fact]
    public void Projection_RecognizesStructuredPathsAndStillRedactsSecrets()
    {
        var item = TurnStepProjection.Project([], new()
        {
            Type = AgentStreamEventType.PlanUpdated,
            Content = """{"plan":[{"step":"Modify src/OpenAgent.Application/Execution/RuntimeAgentExecutor.cs"},{"step":"token=private"}]}"""
        });
        Assert.Equal("Modify src/OpenAgent.Application/Execution/RuntimeAgentExecutor.cs", item!.Plan![0].Step);
        Assert.Equal("…", item.Plan[1].Step);
    }

    [Theory]
    [InlineData("completed", false)]
    [InlineData("failed", false)]
    [InlineData("completed", true)]
    [InlineData("failed", true)]
    public void Observe_TerminalOnlyToolEvent_PreservesResultWithoutDuration(string status, bool patch)
    {
        SessionUpdate terminal = patch
            ? new ToolCallUpdate("a") { Status = status }
            : new ToolCall("a", "search") { Status = status };
        VerifyToolTiming(terminal, null, status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Observe_TerminalNameUpdate_PreservesEarlierStart(bool patch)
    {
        SessionUpdate start = patch
            ? new ToolCallUpdate("a") { Status = "in_progress" }
            : new ToolCall("a", "tool");
        VerifyToolTiming(new ToolCallUpdate("a") { Status = "completed", Name = "search" }, start, "completed");
    }

    private static void VerifyToolTiming(SessionUpdate terminal, SessionUpdate? start, string expectedState)
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var journal = new ConversationTurnJournal(Options.Create(new OpenCodeOptions { SessionStateRoot = root }));
            TurnContext turn = new() { TenantId = "t", UserId = "u", TraceId = "trace", ConversationId = "c" };
            using var writer = journal.Begin(turn, "hello");
            var mapper = new AcpEventMapper();
            if (start != null) writer.Observe(Assert.Single(mapper.Map(start)));

            var events = mapper.Map(terminal).ToArray();
            Assert.Equal([AgentStreamEventType.ToolCall, AgentStreamEventType.ToolResult], events.Select(item => item.Type));
            Assert.Null(writer.Observe(events[0])!.DurationMilliseconds);
            var result = writer.Observe(events[1])!;
            Assert.Equal(expectedState, result.State);
            if (start == null) Assert.Null(result.DurationMilliseconds);
            else Assert.True(result.DurationMilliseconds >= 0);
            writer.Finish("completed");
            Assert.Equal(result, Assert.Single(Assert.Single(journal.Read("t", "u", "c")).Steps));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Replay_SeparatesTurnsAndOwners_AndNeverPromotesUnknownResults()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var journal = new ConversationTurnJournal(Options.Create(new OpenCodeOptions { SessionStateRoot = root }));
            TurnContext turn = new() { TenantId = "t", UserId = "u", TraceId = "reused", ConversationId = "c" };
            AgentStreamEvent call = new()
            {
                Type = AgentStreamEventType.ToolCall, ToolCallId = "a", ToolName = "search",
                ToolArguments = new { token = "private" }, Content = "private"
            };
            using (var first = journal.Begin(turn, "hello"))
            {
                first.Observe(new() { Type = AgentStreamEventType.ExecutionStatus, QueueMilliseconds = 42 });
                Assert.Null(first.Observe(call)!.DurationMilliseconds);
                var result = first.Observe(call with { Type = AgentStreamEventType.ToolResult, ToolFailed = true });
                Assert.True(result!.DurationMilliseconds >= 0);
                Assert.Equal(result, first.Observe(call));
                first.Observe(call with { ToolCallId = "b" });
                first.Observe(call with { Type = AgentStreamEventType.ApprovalRequested, ApprovalId = "approval" });
                Assert.Equal("waiting_approval", Assert.Single(journal.Read("t", "u", "c")).State);
                first.Observe(call with { Type = AgentStreamEventType.ApprovalResolved, ApprovalId = "approval", ApprovalState = "Denied" });
                first.Observe(new() { Type = AgentStreamEventType.PlanUpdated, Content = """{"plan":[{"step":"token=private","status":"pending"}]}""" });
                first.Fail("RuntimeMemoryLimitExceeded");
                first.Finish("completed");
            }
            using (var second = journal.Begin(turn, "again"))
            {
                second.Observe(call);
                second.Observe(call with { Type = AgentStreamEventType.ToolResult });
                second.Finish("completed");
            }
            using (var cancelled = journal.Begin(turn, "cancel"))
            {
                cancelled.Observe(call with { Type = AgentStreamEventType.ApprovalRequested, ApprovalId = "pending" });
                cancelled.Finish("cancelled");
            }
            Assert.Empty(journal.Read("other", "u", "c"));
            Assert.Empty(journal.Read("t", "other", "c"));
            var history = journal.Read("t", "u", "c");
            Assert.Equal(3, history.Count);
            Assert.Equal("cancelled", history[2].State);
            Assert.Equal("unknown", Assert.Single(history[2].Steps).State);
            Assert.NotEqual(history[0].Id, history[1].Id);
            Assert.Equal("failed", history[0].State);
            Assert.Equal("RuntimeMemoryLimitExceeded", history[0].ErrorCode);
            Assert.Equal(42, history[0].QueueMilliseconds);
            Assert.NotNull(history[0].EndedAt);
            Assert.Equal(["failed", "unknown", "denied", "snapshot"], history[0].Steps.Select(step => step.State));
            Assert.Equal("completed", Assert.Single(history[1].Steps).State);
            Assert.True(history[0].Steps[0].DurationMilliseconds >= 0);
            Assert.Null(history[0].Steps[1].DurationMilliseconds);
            Assert.True(history[0].Steps[2].DurationMilliseconds >= 0);
            Assert.Null(history[0].Steps[3].DurationMilliseconds);
            Assert.Null(history[2].Steps[0].DurationMilliseconds);
            using var unmatched = journal.Begin(turn, "result only");
            Assert.Null(unmatched.Observe(call with { Type = AgentStreamEventType.ToolResult })!.DurationMilliseconds);
            Assert.DoesNotContain("private", JsonSerializer.Serialize(history));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
