using System.Diagnostics;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using OpenAgent.Application.Tooling.Abstractions;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Contracts.Security;
using OpenAgent.Runtime;
using OpenAgent.Engine.Hosting;
using Xunit;
using StreamingHost = OpenAgent.Engine.Tests.Hosting.SseToolStreamingTests.StreamingHost;

namespace OpenAgent.Engine.Tests.Hosting;

public sealed class ConversationTurnRecoveryTests
{
    private const string ChildRoot = "OPENAGENT_TEST_TURN_RECOVERY_ROOT";
    private const string ConversationId = "receipt-test";
    private const string Detail = "/api/v1/agent/conversations/" + ConversationId;

    [Fact]
    public async Task ReopenAfterProcessDeathPreservesReceiptsWithoutDispatch()
    {
        // VSTest starts this same fixture in a separate OS process so the parent can kill
        // the Engine with the external effect already committed and the MCP reply still blocked.
        if (Environment.GetEnvironmentVariable(ChildRoot) is { } childRoot)
        {
            await using StreamingHost host = await StartAsync(childRoot);
            await File.WriteAllTextAsync(Path.Combine(childRoot, "endpoint.tmp"), host.Endpoint);
            File.Move(Path.Combine(childRoot, "endpoint.tmp"), Path.Combine(childRoot, "endpoint"));
            await Task.Delay(TimeSpan.FromMinutes(2));
            return;
        }

        string root = Directory.CreateTempSubdirectory("openagent-turn-").FullName;
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(80));
        CancellationToken ct = timeout.Token;
        ProcessStartInfo start = new("dotnet") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("vstest");
        start.ArgumentList.Add(typeof(ConversationTurnRecoveryTests).Assembly.Location);
        start.ArgumentList.Add("--TestCaseFilter:FullyQualifiedName=" + GetType().FullName + "." + nameof(ReopenAfterProcessDeathPreservesReceiptsWithoutDispatch));
        start.Environment[ChildRoot] = root;
        using Process child = Process.Start(start)!;
        try
        {
            string endpoint = Path.Combine(root, "endpoint");
            while (!File.Exists(endpoint) && !child.HasExited) await Task.Delay(50, ct);
            Assert.False(child.HasExited);
            using HttpClient client = new() { BaseAddress = new Uri(await File.ReadAllTextAsync(endpoint, ct)) };
            using (var done = await SendAsync(client, "control", ct))
                Assert.Contains("event: done", await done.Content.ReadAsStringAsync(ct));
            var persisted = await client.GetFromJsonAsync<ConversationRecord>(Detail, ct);
            Assert.Equal("completed", Assert.Single(persisted!.Turns!).State);
            using (var stream = await SendAsync(client, "tickets", ct))
            {
                while (!File.Exists(Path.Combine(root, "ticket-b"))) await Task.Delay(40, ct);
            } // closing only the browser stream keeps the producer alive
            var live = await client.GetFromJsonAsync<ConversationRecord>(Detail, ct);
            Assert.Equal("running", live!.Turns![1].State);
            Assert.Equal("pending", live.Turns[1].Operations.Last().State);
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync(ct);

            for (int restart = 0; restart < 2; restart++)
            {
                await using var recovered = await StartAsync(root, persisted);
                using HttpClient reopened = new() { BaseAddress = new Uri(recovered.Endpoint) };
                for (int refresh = 0; refresh < 2; refresh++)
                {
                    var detail = await reopened.GetFromJsonAsync<ConversationRecord>(Detail, ct);
                    Assert.Equal(ConversationStatus.Interrupted, detail!.Status);
                    Assert.Equal("completed", detail.Turns![0].State);
                    var turn = detail.Turns[1];
                    Assert.Equal("tickets", turn.Input);
                    Assert.Equal("interrupted", turn.State);
                    Assert.Collection(turn.Operations,
                        a => { Assert.Equal("create_a", a.Name); Assert.Equal("completed", a.State); Assert.Equal("TICKET-A", a.Result); },
                        b => { Assert.Equal("create_b", b.Name); Assert.Equal("unknown", b.State); Assert.Null(b.Result); });
                }
            }
            Assert.Single(await File.ReadAllLinesAsync(Path.Combine(root, "ticket-a"), ct));
            Assert.Single(await File.ReadAllLinesAsync(Path.Combine(root, "ticket-b"), ct));
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string message, CancellationToken ct)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, "/api/v1/agent/chat/stream")
        {
            Content = JsonContent.Create(new { message })
        };
        request.Headers.Add("X-Agent-Id", "default");
        request.Headers.Add("X-Conversation-Id", ConversationId);
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        return response;
    }

    private static async Task<StreamingHost> StartAsync(string root, ConversationRecord? persisted = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["OpenCode:SessionStateRoot"] = root }).Build();
        var driver = new TicketDriver();
        var host = await StreamingHost.StartAsync(driver, configure: services =>
        {
            services.AddAgentHost(configuration, options => { options.EnableJwtAuth = false; options.EnableSwagger = false; });
            services.AddOpenCodeRuntime(configuration);
            services.AddSingleton<IAgentFeatureFactory>(new Tickets(root));
        }, configureApplication: app => app.MapRuntimeToolBridge(), useConversationRuns: true);
        driver.Bridge = host.Services.GetRequiredService<RuntimeToolBridge>();
        Assert.True(await host.Store.CreateAsync(persisted is null ? new ConversationRecord
        {
            ConversationId = ConversationId, UserId = "user-1", TenantId = "tenant-1", AgentId = "default"
        } : persisted with { Turns = null }));
        return host;
    }

    private sealed class Tickets(string root) : IAgentFeatureFactory
    {
        public Task<AgentFeature> CreateAsync(string agentId, AgentConfig config, IAgentUserContext user, CancellationToken ct) =>
            Task.FromResult(new AgentFeature { Tools = [
                AIFunctionFactory.Create(() =>
                {
                    File.AppendAllText(Path.Combine(root, "ticket-a"), "TICKET-A" + Environment.NewLine);
                    return "TICKET-A";
                }, "create_a"),
                AIFunctionFactory.Create(async (CancellationToken token) =>
                {
                    await File.AppendAllTextAsync(Path.Combine(root, "ticket-b"), "TICKET-B" + Environment.NewLine, token);
                    await Task.Delay(Timeout.Infinite, token);
                    return "TICKET-B";
                }, "create_b")
            ] });
    }

    private sealed class TicketDriver : IAgentRuntimeDriver
    {
        internal RuntimeToolBridge Bridge { get; set; } = null!;

        public async IAsyncEnumerable<AgentStreamEvent> RunAsync(RuntimeInvocation invocation,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (invocation.Messages.Last().Content == "tickets")
            {
                TurnContext turn = invocation.Turn;
                await using var lease = await Bridge.RegisterAsync(invocation.Tools, cancellationToken,
                    turn.ConversationId!, turn.UserId, "test", turn.AgentId!);
                using HttpClient http = new();
                foreach (var header in lease.Server.Headers!) http.DefaultRequestHeaders.Add(header.Name, header.Value);
                await using var client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
                {
                    Endpoint = new Uri(lease.Server.Url!), TransportMode = HttpTransportMode.StreamableHttp
                }, http), cancellationToken: cancellationToken);
                await client.CallToolAsync("create_a", cancellationToken: cancellationToken);
                await client.CallToolAsync("create_b", cancellationToken: cancellationToken);
            }
            yield return new AgentStreamEvent { Type = AgentStreamEventType.Content, Content = "done" };
        }
    }
}
