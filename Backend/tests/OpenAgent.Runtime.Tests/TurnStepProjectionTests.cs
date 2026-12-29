using System.Text.Json;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Requests;
using OpenAgent.Runtime;
using Xunit;

namespace OpenAgent.Runtime.Tests;

public sealed class TurnStepProjectionTests
{
    [Fact]
    public void Project_Plan_KeepsFirst64Items()
    {
        string json = BuildPlan(65);

        TurnStep? step = TurnStepProjection.Project([], new AgentStreamEvent
        {
            Type = AgentStreamEventType.PlanUpdated,
            Content = json
        });

        Assert.NotNull(step);
        Assert.Equal(64, step!.Plan!.Count);
        Assert.Equal("step-1", step.Plan[0].Step);
        Assert.Equal("step-64", step.Plan[63].Step);
    }

    [Fact]
    public void Project_SamePlan_ReturnsPriorReference()
    {
        string json = BuildPlan(3);
        TurnStep first = TurnStepProjection.Project([], new AgentStreamEvent
        {
            Type = AgentStreamEventType.PlanUpdated,
            Content = json
        })!;

        TurnStep? second = TurnStepProjection.Project([first], new AgentStreamEvent
        {
            Type = AgentStreamEventType.PlanUpdated,
            Content = json
        });

        Assert.Same(first, second);
    }

    [Fact]
    public void Project_ChangedPlan_ReplacesPlanKeepingSequence()
    {
        TurnStep first = TurnStepProjection.Project([], new AgentStreamEvent
        {
            Type = AgentStreamEventType.PlanUpdated,
            Content = BuildPlan(2)
        })!;

        TurnStep? changed = TurnStepProjection.Project([first], new AgentStreamEvent
        {
            Type = AgentStreamEventType.PlanUpdated,
            Content = """{"plan":[{"step":"step-1","status":"completed"},{"step":"step-2","status":"pending"}]}"""
        });

        Assert.NotNull(changed);
        Assert.NotSame(first, changed);
        Assert.Equal(first.Sequence, changed!.Sequence);
        Assert.Equal("completed", changed.Plan![0].Status);
    }

    [Fact]
    public void Project_TerminalToolState_ReturnsPriorWithoutReplacement()
    {
        TurnStep running = TurnStepProjection.Project([], new AgentStreamEvent
        {
            Type = AgentStreamEventType.ToolCall,
            ToolCallId = "call-1",
            ToolName = "search"
        })!;
        TurnStep completed = TurnStepProjection.Project([running], new AgentStreamEvent
        {
            Type = AgentStreamEventType.ToolResult,
            ToolCallId = "call-1",
            ToolFailed = false
        })!;

        TurnStep? duplicate = TurnStepProjection.Project([completed], new AgentStreamEvent
        {
            Type = AgentStreamEventType.ToolResult,
            ToolCallId = "call-1",
            ToolFailed = true
        });

        Assert.Equal("completed", completed.State);
        Assert.Same(completed, duplicate);
    }

    [Fact]
    public void Project_FindsPriorBeyondFirstStep_AndDetectsPlanCountChange()
    {
        TurnStep first = TurnStepProjection.Project([], new AgentStreamEvent
        {
            Type = AgentStreamEventType.ToolCall,
            ToolCallId = "call-1",
            ToolName = "search"
        })!;
        TurnStep second = TurnStepProjection.Project([first], new AgentStreamEvent
        {
            Type = AgentStreamEventType.ToolCall,
            ToolCallId = "call-2",
            ToolName = "read"
        })!;

        TurnStep? updated = TurnStepProjection.Project([first, second], new AgentStreamEvent
        {
            Type = AgentStreamEventType.ToolCall,
            ToolCallId = "call-2",
            ToolName = "read"
        });

        Assert.Equal(2, updated!.Sequence);

        TurnStep plan2 = TurnStepProjection.Project([], new AgentStreamEvent
        {
            Type = AgentStreamEventType.PlanUpdated,
            Content = BuildPlan(2)
        })!;
        TurnStep? plan3 = TurnStepProjection.Project([plan2], new AgentStreamEvent
        {
            Type = AgentStreamEventType.PlanUpdated,
            Content = BuildPlan(3)
        });

        Assert.NotSame(plan2, plan3);
        Assert.Equal(3, plan3!.Plan!.Count);
    }

    private static string BuildPlan(int count)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("plan");
            for (int index = 1; index <= count; index++)
            {
                writer.WriteStartObject();
                writer.WriteString("step", $"step-{index}");
                writer.WriteString("status", "pending");
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }
}
