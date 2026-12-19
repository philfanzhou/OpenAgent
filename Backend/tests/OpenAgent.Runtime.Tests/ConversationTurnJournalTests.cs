using System.Text.Json;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Runtime.OpenCode;
using Xunit;

namespace OpenAgent.Runtime.Tests;

public sealed class ConversationTurnJournalTests
{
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
