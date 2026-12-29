using System.Text.Json;
using OpenAgent.Capabilities.Files.Requests;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Capabilities.Files.Tools;

internal sealed class FileExchangeCapabilitySource(FileExchangeContext exchange) : ICapabilitySource
{
    private const string InvalidArgumentsCode = "invalid_arguments";
    private const string FileExchangeFailedCode = "file_exchange_failed";
    private static readonly JsonSerializerOptions ImportJsonOptions = new(JsonSerializerDefaults.Web);

    public Task<IReadOnlyList<CapabilityDefinition>> DiscoverAsync(
        string agentId, AgentConfig config, IAgentUserContext user, CancellationToken cancellationToken)
    {
        IReadOnlyList<CapabilityDefinition> definitions = exchange.Enabled
            ? [new("import_file",
                "Restore a previous conversation file to the workspace. Current attachments are already available. "
                + "Returns metadata and a relativePath for native read/bash tools; does not put binary data in the prompt. "
                + "Call list_files to discover IDs. Write revisions under outputs/.",
                """{"type":"object","properties":{"fileId":{"type":"string"}},"required":["fileId"],"additionalProperties":false}""",
                AgentResourceType.Tool, "file-assets", ImportAsync)]
            : [];
        return Task.FromResult(definitions);
    }

    private async Task<ToolResult> ImportAsync(IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        if (!arguments.TryGetValue("fileId", out object? value) || string.IsNullOrWhiteSpace(value?.ToString()))
        {
            return ToolResult.Error("'fileId' is required.", InvalidArgumentsCode);
        }
        try
        {
            return JsonSerializer.Serialize(await exchange.ImportAsync(value!.ToString()!, ct).ConfigureAwait(false),
                ImportJsonOptions);
        }
        catch (AgentException error)
        {
            return FileExchangeFailedError(error);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return ToolResult.Error("The workspace file could not be transferred.", FileExchangeFailedCode);
        }
    }

    private static ToolResult FileExchangeFailedError(Exception error) => ToolResult.Error(error.Message, FileExchangeFailedCode);
}
