using Microsoft.Extensions.Configuration;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Engine.Hosting;
using OpenAgent.Runtime;
using OpenAgent.Runtime.Tests;
using Xunit;
using static OpenAgent.Engine.Tests.Hosting.SseToolStreamingTests;

namespace OpenAgent.Engine.Tests.Hosting;

public sealed class LiveModelSmokeTests
{
    private sealed class LiveModelFactAttribute : OpenCodeFactAttribute
    {
        public LiveModelFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("OPENAGENT_RUN_LIVE_MODEL") != "1")
                Skip = "Opt in with OPENAGENT_RUN_LIVE_MODEL=1. This test sends a paid model request.";
        }
    }

    [LiveModelFact]
    public async Task OpenCode_PersistsLiveGlmReply()
    {
        string root = Path.Combine(Path.GetTempPath(), "acp-http-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenCode:Executable"] = Environment.GetEnvironmentVariable("OPENAGENT_TEST_OPENCODE"),
                ["OpenCode:WorkspaceRoot"] = Path.Combine(root, "workspace"),
                ["OpenCode:SessionStateRoot"] = Path.Combine(root, "sessions"),
                ["OpenCode:TurnTimeoutSeconds"] = "60"
            }).Build();
            await using StreamingHost host = await StreamingHost.StartAsync(
                configure: services => services.AddOpenCodeRuntime(config),
                model: new LlmConfig
                {
                    ModelId = "glm-5.3-flash",
                    Endpoint = "https://open.bigmodel.cn/api/coding/paas/v4",
                    ApiKey = Environment.GetEnvironmentVariable("OPENAGENT_TEST_GLM_KEY")
                        ?? throw new InvalidOperationException("Set OPENAGENT_TEST_GLM_KEY for this opt-in test.")
                });
            var first = await host.PostStreamAsync("real-acp-conversation", message: "Reply only with OA_LIVE_OK. Do not use tools.");
            Assert.DoesNotContain(first, frame => frame.Event == "error");
            Assert.Single(first, frame => frame.Event == "done");
            ConversationRecord record = (await host.Store.GetRecordAsync("tenant-1", "real-acp-conversation"))!;
            Assert.Equal(ConversationStatus.Completed, record.Status);
            Assert.Contains(record.Messages, m => m.Role == "assistant" && m.Content.Contains("OA_LIVE_OK", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
