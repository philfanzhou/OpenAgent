using System.Text.Json;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Runtime.Acp.Processes;
using OpenAgent.Runtime.OpenCode;

namespace OpenAgent.Runtime.Pi;

internal static class PiProcessConfiguration
{
    private const string ModelKeyVariable = "OPENAGENT_PI_MODEL_KEY";

    internal static AcpProcessOptions Launch(PiOptions options, RuntimeInvocation invocation, string workspace, string agentDirectory)
    {
        var environment = new Dictionary<string, string>
        {
            [ModelKeyVariable] = invocation.Profile.Model.ApiKey,
            ["PI_CODING_AGENT_DIR"] = agentDirectory,
            ["HOME"] = agentDirectory,
            ["USERPROFILE"] = agentDirectory
        };
        foreach (var (server, index) in (invocation.McpServers ?? []).Select((server, index) => (server, index)))
            if (server.Type == "http" && server.DisabledTools is { Count: > 0 } && server.Credential is { } auth)
                environment[$"OPENAGENT_PI_MCP_{index}"] = auth.Value;
        foreach (string name in new[] { "PATH", "SystemRoot", "WINDIR", "NODE_EXTRA_CA_CERTS" })
            if (Environment.GetEnvironmentVariable(name) is { } value)
                environment[name] = value;

        return new AcpProcessOptions(options.Executable, ["--agent-dir", agentDirectory,
            "--session-dir", Path.Combine(agentDirectory, "sessions"), "--no-delegation", "--quiet-startup",
            "--model", "openagent/" + invocation.Profile.Model.ModelId])
        {
            WorkingDirectory = workspace,
            EnvironmentMode = AcpEnvironmentMode.AllowList,
            Environment = environment
        };
    }

    internal static async Task WriteAsync(PiOptions options, RuntimeInvocation invocation, string workspace, string directory, CancellationToken ct)
    {
        LlmConfig model = invocation.Profile.Model;
        string api = model.Format switch
        {
            ApiFormat.OpenAIChatCompletions => "openai-completions",
            ApiFormat.OpenAIResponses => "openai-responses",
            ApiFormat.AnthropicMessages => "anthropic-messages",
            _ => throw new ArgumentOutOfRangeException(nameof(model.Format))
        };
        // Pi 的 Anthropic 客户端会自行追加 /v1/messages，平台模型地址可已包含 /v1。
        string baseUrl = model.Endpoint;
        if (model.Format == ApiFormat.AnthropicMessages && Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? endpoint))
        {
            string path = endpoint.AbsolutePath.TrimEnd('/');
            if (path.EndsWith("/v1", StringComparison.Ordinal))
            {
                baseUrl = new UriBuilder(endpoint) { Path = path[..^3] }.Uri.AbsoluteUri.TrimEnd('/');
            }
        }
        int context = model.ContextTokens > 0 ? model.ContextTokens : 128_000;
        string modelConfig = JsonSerializer.Serialize(new
        {
            providers = new
            {
                openagent = new
                {
                    baseUrl,
                    apiKey = "$" + ModelKeyVariable,
                    api,
                    models = new[] { new { id = model.ModelId, name = model.ModelId, reasoning = false,
                        input = model.Modality == ModelModality.Multimodal ? new[] { "text", "image" } : ["text"],
                        cost = new { input = 0, output = 0, cacheRead = 0, cacheWrite = 0 },
                        contextWindow = context, maxTokens = Math.Max(1, Math.Min(16_384, context / 4)) } }
                }
            }
        });
        await File.WriteAllTextAsync(Path.Combine(directory, "models.json"), modelConfig, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(invocation.Instructions))
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "APPEND_SYSTEM.md"), invocation.Instructions, ct).ConfigureAwait(false);
        }
        string extensionDir = Path.Combine(directory, "extensions");
        OpenCodeWorkspace.CreatePrivateDirectory(extensionDir);
        bool hasMcpTools = invocation.Tools.Count > 0 || invocation.McpServers is { Count: > 0 };
        // ACP HTTP entries have no toolExposure field. Register filtered servers once through
        // the same native Pi MCP extension and never also pass them unfiltered via session/new.
        var filtered = (invocation.McpServers ?? []).Select((server, index) => (server, index))
            .Where(item => item.server.Type == "http" && item.server.DisabledTools is { Count: > 0 }
                && McpServerName.IsValid(item.server.Name))
            .Select(item => new
            {
                name = item.server.Name, url = item.server.Url,
                header = item.server.Credential?.Header, variable = $"OPENAGENT_PI_MCP_{item.index}",
                toolExposure = item.server.DisabledTools!.Distinct(StringComparer.Ordinal).ToDictionary(name => name, _ => "hidden")
            });
        string extension = $$"""
            export default function (pi) {
              for (const entry of JSON.parse({{JsonSerializer.Serialize(JsonSerializer.Serialize(filtered))}})) {
                pi.registerMcpServer(entry.name, {
                  type: 'http', url: entry.url, headers: entry.header ? { [entry.header]: process.env[entry.variable] } : {}, exposure: 'deferred', toolExposure: entry.toolExposure
                });
              }
              const allowed = new Set({{JsonSerializer.Serialize(options.AllowedNativeTools)}});
              const hasMcpTools = {{JsonSerializer.Serialize(hasMcpTools)}};
              const canUse = name => allowed.has(name) ||
                (hasMcpTools && (name === 'tool_search' || name.startsWith('mcp__')));
              pi.on('before_agent_start', () => {
                pi.setActiveTools(pi.getActiveTools().filter(canUse));
              });
              pi.on('context_with_system', ({messages}) => {
                for (const message of messages) {
                  if (message.role !== 'system' || !message.sections) continue;
                  // Drop Pi's SDK documentation index, leaving the agent addendum intact.
                  delete message.sections.docs;
                  if (!hasMcpTools) delete message.sections.mcp_servers;
                }
              });
              pi.on('tool_call', event => {
                if (!canUse(event.toolName)) return {block: true, reason: 'Tool is not enabled by the OpenAgent host'};
              });
            }
            """;
        await File.WriteAllTextAsync(Path.Combine(extensionDir, "openagent.ts"), extension, ct).ConfigureAwait(false);
        if (invocation.Skills?.Count > 0)
        {
            string settings = JsonSerializer.Serialize(new { skills = new[] { Path.Combine(workspace, ".opencode", "skills") } });
            await File.WriteAllTextAsync(Path.Combine(directory, "settings.json"), settings, ct).ConfigureAwait(false);
        }
    }
}
