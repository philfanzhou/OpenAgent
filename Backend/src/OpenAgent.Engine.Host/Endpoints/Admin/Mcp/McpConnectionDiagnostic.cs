using System.Diagnostics;
using System.Text.Json;
using ModelContextProtocol.Client;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;

namespace OpenAgent.Engine.Host.Endpoints.Admin.Mcp;

internal static class McpConnectionDiagnostic
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    internal static async Task<McpConnectionTestResult> TestAsync(
        Uri endpoint, McpServerType type, string? protocolVersion, CancellationToken cancellationToken,
        ToolInvocation? invocation = null, McpCredential? credential = null, TimeSpan? timeout = null)
    {
        TimeSpan limit = timeout ?? Timeout;
        var result = new McpConnectionTestResult();
        var stopwatch = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(limit);
        // Apply the same deadline to transport cleanup (including HTTP session DELETE), not just RPC calls.
        using var httpClient = new HttpClient(new DeadlineHandler(deadline.Token, endpoint, credential)
        {
            InnerHandler = new SocketsHttpHandler { AllowAutoRedirect = false }
        }) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        try
        {
            await using var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = endpoint,
                Name = "MCP connection diagnostic",
                TransportMode = type == McpServerType.SSE ? HttpTransportMode.Sse : HttpTransportMode.StreamableHttp,
                ConnectionTimeout = limit
            }, httpClient);
            await using McpClient client = await McpClient.CreateAsync(transport, new McpClientOptions
            {
                ClientInfo = new() { Name = "OpenAgent connection diagnostic", Version = "1" },
                // A specified version is an exact requirement in the SDK, not a best-effort HTTP header.
                ProtocolVersion = protocolVersion,
                InitializationTimeout = limit
            }, cancellationToken: deadline.Token).ConfigureAwait(false);
            result.Connected = true;
            result.ServerName = client.ServerInfo.Name;
            result.ServerVersion = client.ServerInfo.Version;
            result.ProtocolVersion = client.NegotiatedProtocolVersion;
            if (client.ServerCapabilities.Tools is not null)
            {
                // This SDK overload follows all nextCursor pages before returning any catalog.
                IList<McpClientTool> tools = await client.ListToolsAsync(cancellationToken: deadline.Token).ConfigureAwait(false);
                result.Tools = tools.Select(tool => new McpToolDefinition
                {
                    Name = tool.ProtocolTool.Name,
                    Title = tool.ProtocolTool.Title,
                    Description = tool.ProtocolTool.Description,
                    InputSchema = tool.ProtocolTool.InputSchema.Clone(),
                    OutputSchema = tool.ProtocolTool.OutputSchema?.Clone()
                }).ToArray();
            }
            if (invocation is not null)
            {
                // The catalog may have changed since approval was requested.
                if (!McpToolEndpoints.Supported(invocation.Server, invocation.Name, result.Tools))
                {
                    result.Error = "MCP tool is missing or ambiguous.";
                    return result;
                }
                var response = await client.CallToolAsync(invocation.Name,
                    invocation.Arguments.Deserialize<Dictionary<string, object?>>(), cancellationToken: deadline.Token).ConfigureAwait(false);
                invocation.Blocks = response.Content.Count;
                if (response.IsError == true)
                {
                    result.Error = "MCP tool reported an error.";
                    return result;
                }
            }
            result.Success = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (deadline.IsCancellationRequested
            || exception is OperationCanceledException or TimeoutException)
        {
            // SDK 的 ConnectionTimeout/InitializationTimeout 与 deadline 同为 limit：计时器竞争或调度延迟下
            // SDK 可能先以取消/超时异常结束（此时 deadline 尚未标记），同样归为诊断超时而非通用初始化失败。
            result.Error = $"MCP connection test timed out after {limit.TotalSeconds:0} seconds.";
        }
        catch (HttpRequestException exception)
        {
            string status = exception.StatusCode is { } code ? $" (HTTP {(int)code})" : string.Empty;
            result.Error = result.Connected
                ? $"MCP tool catalog HTTP request failed{status}."
                : $"MCP HTTP connection failed{status}.";
        }
        catch (Exception)
        {
            // Neither SDK exception messages nor remote response bodies are safe to return to the browser.
            result.Error = result.Connected
                ? "MCP tool catalog could not be read. Check the server's tools/list support."
                : "MCP initialization failed. Check the transport and protocol version.";
        }
        finally
        {
            stopwatch.Stop();
            result.LatencyMs = stopwatch.ElapsedMilliseconds;
        }
        if (result.Error is not null)
        {
            result.Success = false;
            result.Tools = [];
        }
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    internal sealed record ToolInvocation(McpServerConfig Server, string Name, JsonElement Arguments)
    {
        internal int Blocks { get; set; }
    }

    private sealed class DeadlineHandler(CancellationToken deadline, Uri endpoint, McpCredential? credential) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (credential != null)
            {
                if (request.RequestUri?.GetLeftPart(UriPartial.Authority) != endpoint.GetLeftPart(UriPartial.Authority))
                    throw new HttpRequestException("MCP endpoint origin changed.");
                request.Headers.Add(credential.Header, credential.Value);
            }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline, cancellationToken);
            return await base.SendAsync(request, linked.Token).ConfigureAwait(false);
        }
    }
}
