using System.Runtime.CompilerServices;
using OpenAgent.Capabilities.Tests.TestDoubles;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;
using Xunit;

namespace OpenAgent.Application.Tests.TestDoubles;

internal sealed class FileDeliveryRuntimeDriver(bool publish = true, string outcome = "success") : IAgentRuntimeDriver
{
    internal static byte[] Result => [0, 255, 128, 10, 13];

    public async IAsyncEnumerable<AgentStreamEvent> RunAsync(RuntimeInvocation invocation,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        RecordingWorkspaceFiles workspace = new();
        workspace.Outputs["outputs/result.bin"] = Result;
        RuntimeFilePreparation prepared = await invocation.PrepareFilesAsync!(workspace, cancellationToken);
        try
        {
            Assert.DoesNotContain(invocation.Tools, tool => tool.Name == "export_file");
            if (publish)
            {
                RuntimeTool deliver = Assert.Single(invocation.Tools, tool => tool.Name == "publish_files");
                Dictionary<string, object?> deliverArgs = new() { ["paths"] = new[] { "outputs/result.bin" } };
                yield return new() { Type = AgentStreamEventType.ToolCall, ToolName = deliver.Name, ToolCallId = "publish", ToolArguments = deliverArgs };
                string delivered = await deliver.InvokeAsync(deliverArgs, cancellationToken);
                yield return new() { Type = AgentStreamEventType.ToolResult, ToolName = deliver.Name, ToolCallId = "publish", Content = delivered };
            }
            yield return new() { Type = AgentStreamEventType.Content, Content = "Prepared result." };
            if (outcome == "failed")
            {
                throw new InvalidOperationException("Model disconnected.");
            }
            if (outcome == "cancelled")
            {
                throw new OperationCanceledException("Turn cancelled.");
            }
            await prepared.SaveOutputsAsync!(cancellationToken);
            await prepared.Lease.DisposeAsync();
            yield return new() { Type = AgentStreamEventType.Usage };
            await invocation.CommitAsync!(cancellationToken);
        }
        finally
        {
            await prepared.Lease.DisposeAsync();
        }
    }
}
