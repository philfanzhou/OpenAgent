using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Conversation;
using Xunit;
using static OpenAgent.Engine.Tests.Hosting.ScenarioFactAttribute;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>
/// 组合场景：能力两两组合与完整业务闭环（外部 MCP 订单 → 租户知识库政策 → 报表 Skill 真实计算 →
/// 导出下载 → 跨租户不可见），以及权限变更与异常路径。
/// </summary>
public sealed partial class OpenCodeSseTests
{
    private const string Combined = "combined";

    /// <summary>
    /// 报表 Skill 的执行脚本（模型台词）：订单与政策文本原样交给 Skill 附带的 Python 脚本，
    /// 佣金由脚本计算并写成 CSV，再经平台发布。模型与测试都不做任何算术。
    /// </summary>
    private static async Task RunReportSkillAsync(ModelCall call, string python)
    {
        switch (call.ToolResults.Length)
        {
            case 0:
                await call.CallAsync(call.Tool("orders_list_orders"), new { });
                break;
            case 1:
                await call.CallAsync(call.Tool("search_knowledge_base"), new { query = "sales commission rate", limit = 3 });
                break;
            case 2:
                string input = ScenarioScripts.ScriptInput(
                    ScenarioScripts.ToolText(call.ToolResults[0]), ScenarioScripts.ToolText(call.ToolResults[1]));
                await call.CallAsync(call.Tool("shell"), new
                {
                    command = python + " .opencode/skills/" + ScenarioSkills.ReportSkill + "/scripts/report.py <<'SKILL_EOF'\n"
                        + input + "\nSKILL_EOF"
                });
                break;
            case 3:
                await call.CallAsync(call.Tool("publish_files"), new { paths = new[] { "outputs/commission_report.csv" } });
                break;
            default:
                await call.TextAsync("report-ready");
                break;
        }
    }

    /// <summary>解析报表 CSV：返回以首列（客户名 / TOTAL）为键的整行。断言直接面向下载到的文件内容。</summary>
    private static Dictionary<string, string> ParseReport(string csv)
    {
        string[] lines = csv.Trim().Split('\n');
        Assert.Equal("customer,amount,rate,commission", lines[0]);
        Assert.Equal(5, lines.Length);
        return lines.Skip(1).ToDictionary(line => line.Split(',')[0], line => line, StringComparer.Ordinal);
    }

    private static async Task<ScenarioHost> StartReportHostAsync(ScenarioModel model, ScenarioMcpServer orders, ScenarioVectorStore store)
    {
        ScenarioHost host = await ScenarioHost.StartAsync(new ScenarioOptions { NativeTools = ["bash"], EnableFiles = true });
        foreach (string tenantId in new[] { ScenarioWorld.TenantA, ScenarioWorld.TenantB })
        {
            host.World.AddModel(model.Profile(tenantId, "default-model"));
            host.World.SeedAgent(tenantId, "default", config =>
            {
                config.OpenCode.DefaultLlmProfileId = "default-model";
                config.Rag = new RagConfig { Enabled = true, Instances = [QdrantInstance(store)] };
            });
            host.World.AddMcpServer(tenantId, "orders", orders.Endpoint, headerValue: TenantCredential(tenantId));
            await ScenarioSkills.UploadAsync(host, tenantId, "author-" + tenantId, ScenarioSkills.ReportPackage());
        }
        return host;
    }

    [ScenarioFact]
    [Trait(CategoryTrait, Combined)]
    [Trait(IdTrait, "COMBO-01")]
    [Trait(IdTrait, "COMBO-02")]
    [Trait(IdTrait, "COMBO-04")]
    public async Task Scenario_Combined_CommissionReportIsComputedDownloadedAndIsolatedPerTenant()
    {
        await using ScenarioMcpServer orders = await ScenarioMcpServer.StartAsync();
        await using ScenarioVectorStore store = await ScenarioVectorStore.StartAsync();
        SeedCommissionPolicies(store);
        string python = Environment.GetEnvironmentVariable("OPENAGENT_TEST_PYTHON") ?? "python3";
        await using ScenarioModel model = await ScenarioModel.StartAsync(call => RunReportSkillAsync(call, python));
        await using ScenarioHost host = await StartReportHostAsync(model, orders, store);
        ScenarioIdentity alice = Grant(host, "alice", ScenarioIdentity.FullScopes);
        ScenarioIdentity bob = Grant(host, "bob", ScenarioIdentity.FullScopes, ScenarioWorld.TenantB);
        const string conversationA = "combo-report-a";
        const string conversationB = "combo-report-b";

        SseResult reportA = await host.StreamAsync(alice, conversationA, "生成本季度销售佣金报表");
        SseResult reportB = await host.StreamAsync(bob, conversationB, "生成本季度销售佣金报表");

        AssertCompleted(reportA, host);
        AssertCompleted(reportB, host);
        Assert.Equal("report-ready", reportA.Text);
        Assert.Equal("report-ready", reportB.Text);
        string fileIdA = Assert.Single(host.RecordAsync(ScenarioWorld.TenantA, conversationA)!.Messages
            .Last(message => message.Role == "assistant").FileIds);
        string fileIdB = Assert.Single(host.RecordAsync(ScenarioWorld.TenantB, conversationB)!.Messages
            .Last(message => message.Role == "assistant").FileIds);
        Assert.NotEqual(fileIdA, fileIdB);

        // 下载的是运行时里真实生成并经平台导出的文件；按 CSV 解析后逐行核对。
        (HttpStatusCode statusA, string dispositionA, string csvA) = await DownloadReportAsync(host, alice, fileIdA, conversationA);
        (HttpStatusCode statusB, string dispositionB, string csvB) = await DownloadReportAsync(host, bob, fileIdB, conversationB);
        Assert.Equal(HttpStatusCode.OK, statusA);
        Assert.Equal(HttpStatusCode.OK, statusB);
        Assert.Contains("commission_report.csv", dispositionA, StringComparison.Ordinal);
        Dictionary<string, string> rowsA = ParseReport(csvA);
        Dictionary<string, string> rowsB = ParseReport(csvB);
        // 订单 1000/2000/3000 × tenant-a 的 5%。
        Assert.Equal("Alice,1000.00,0.05,50.00", rowsA["Alice"]);
        Assert.Equal("Bob,2000.00,0.05,100.00", rowsA["Bob"]);
        Assert.Equal("Carol,3000.00,0.05,150.00", rowsA["Carol"]);
        Assert.Equal("TOTAL,,0.05,300.00", rowsA["TOTAL"]);
        // tenant-b 的订单 × 8%：结果随租户政策变化，证明数值来自真实计算而非固定结果。
        Assert.Equal("Alice,2000.00,0.08,160.00", rowsB["Alice"]);
        Assert.Equal("Bob,3000.00,0.08,240.00", rowsB["Bob"]);
        Assert.Equal("Carol,1000.00,0.08,80.00", rowsB["Carol"]);
        Assert.Equal("TOTAL,,0.08,480.00", rowsB["TOTAL"]);
        Assert.DoesNotContain("480.00", csvA, StringComparison.Ordinal);
        Assert.DoesNotContain("300.00", csvB, StringComparison.Ordinal);

        // 跨租户不可见：对方拿不到文件，也在自己的会话里列不出、读不到它。
        Assert.Equal(HttpStatusCode.NotFound, (await DownloadReportAsync(host, bob, fileIdA, conversationB)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await DownloadReportAsync(host, alice, fileIdB, conversationA)).Status);
        // 即便带上对方的会话 ID，也因会话不属于调用方而被拒绝。
        Assert.Equal(HttpStatusCode.NotFound, (await DownloadReportAsync(host, bob, fileIdA, conversationA)).Status);
        using HttpResponseMessage metadata = await host.SendAsync(bob, HttpMethod.Get, "/api/v1/agent/files/" + fileIdA);
        Assert.Equal(HttpStatusCode.NotFound, metadata.StatusCode);
        Assert.DoesNotContain("commission_report.csv", await metadata.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // 两轮都只以各自租户的凭据取数、按各自租户过滤政策。
        Assert.Equal(new[] { "member-a", "member-b" }, orders.Calls.Select(call => call.Credential));
        Assert.Equal(2, store.Searches.Count);
        Assert.Equal(ScenarioWorld.TenantA, store.Searches.ElementAt(0).TenantFilter);
        Assert.Equal(ScenarioWorld.TenantB, store.Searches.ElementAt(1).TenantFilter);
    }

    private static async Task<(HttpStatusCode Status, string Disposition, string Content)> DownloadReportAsync(
        ScenarioHost host, ScenarioIdentity who, string fileId, string conversationId)
    {
        using HttpResponseMessage response = await host.SendAsync(who, HttpMethod.Get,
            $"/api/v1/agent/files/{fileId}/download?conversationId={conversationId}");
        return (response.StatusCode,
            response.Content.Headers.ContentDisposition?.FileName ?? string.Empty,
            await response.Content.ReadAsStringAsync());
    }

    [ScenarioTheory]
    [Trait(CategoryTrait, Combined)]
    [Trait(IdTrait, "COMBO-08")]
    [InlineData("Sales commission policy for tenant-a: the commission rate is 7% this quarter.", "TOTAL,,0.07,420.00")]
    [InlineData("No commission rate has been set.", null)]
    public async Task Scenario_Combined_UploadedPolicyFeedsTheKnowledgeBaseAndThenTheReport(string policy, string? expectedTotal)
    {
        await using ScenarioMcpServer orders = await ScenarioMcpServer.StartAsync();
        await using ScenarioVectorStore store = await ScenarioVectorStore.StartAsync();
        string python = Environment.GetEnvironmentVariable("OPENAGENT_TEST_PYTHON") ?? "python3";
        await using ScenarioModel model = await ScenarioModel.StartAsync(call =>
            call.LastUserText.Contains("ATTACH-POLICY", StringComparison.Ordinal)
                ? call.TextAsync("attached")
                : RunReportSkillAsync(call, python));
        await using ScenarioHost host = await StartReportHostAsync(model, orders, store);
        ScenarioIdentity alice = Grant(host, "alice", ScenarioIdentity.FullScopes);
        JsonElement uploaded = await host.UploadAsync(alice, "policy.txt", "text/plain", System.Text.Encoding.UTF8.GetBytes(policy));

        // 知识库起初是空的：先经真实 RagService 把上传文件的内容写入，再让报表流程使用它。
        string source = uploaded.GetProperty("fileId").GetString()!;
        AssertCompleted(await host.StreamAsync(alice, "policy-source", "ATTACH-POLICY", fileIds: [source]), host);
        using HttpResponseMessage download = await host.SendAsync(alice, HttpMethod.Get,
            $"/api/v1/agent/files/{source}/content?conversationId=policy-source");
        download.EnsureSuccessStatusCode();
        string content = await download.Content.ReadAsStringAsync();
        Assert.Equal(policy, content);
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        IRagService rag = scope.ServiceProvider.GetRequiredService<IRagService>();
        await rag.IndexDocumentAsync(content, new Dictionary<string, object> { ["source"] = source },
            null, new OpenAgent.Contracts.Configuration.RagConfig
            {
                Enabled = true, Instances = [QdrantInstance(store)]
            }, new OpenAgent.Contracts.Security.AgentUserContext { UserId = "alice", TenantId = ScenarioWorld.TenantA });

        SseResult report = await host.StreamAsync(alice, "combo-policy-file", "生成佣金报表");

        AssertCompleted(report, host);
        Assert.Equal(PolicyCollection + ":1", Assert.Single(store.Writes));
        Assert.Single(store.Searches);
        var outputs = host.RecordAsync(ScenarioWorld.TenantA, "combo-policy-file")!.Messages
            .Last(message => message.Role == "assistant").FileIds;
        if (expectedTotal is null)
        {
            Assert.Contains(model.Requests, request => request.Body.GetRawText()
                .Contains("commission rate or orders are missing", StringComparison.Ordinal));
            Assert.Empty(outputs);
            Assert.Single(host.World.FileAssets.Assets);
            return;
        }
        var csv = await DownloadReportAsync(host, alice, Assert.Single(outputs), "combo-policy-file");
        Assert.Equal(HttpStatusCode.OK, csv.Status);
        Assert.Equal(expectedTotal, ParseReport(csv.Content)["TOTAL"]);
    }

    [ScenarioFact]
    [Trait(CategoryTrait, Combined)]
    [Trait(IdTrait, "COMBO-03")]
    public async Task Scenario_Combined_SkillInstructionsDriveExternalToolCalls()
    {
        await using ScenarioMcpServer orders = await ScenarioMcpServer.StartAsync();
        List<string> seen = [];
        async Task Respond(ModelCall call)
        {
            if (call.ToolResults.Length == 0)
            {
                await OpenSkillAsync(call, ScenarioSkills.ReportSkill);
            }
            else if (call.ToolResults.Length == 1)
            {
                seen.Add(ScenarioScripts.ToolText(call.LastToolResult));
                await call.CallAsync(call.Tool("orders_get_order"), new { customer = "Carol" });
            }
            else
            {
                seen.Add(ScenarioScripts.ToolText(call.LastToolResult));
                await call.TextAsync("skill-mcp-done");
            }
        }
        await using ScenarioModel model = await ScenarioModel.StartAsync(Respond);
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        host.World.AddMcpServer(ScenarioWorld.TenantA, "orders", orders.Endpoint, headerValue: "member-a");
        await ScenarioSkills.UploadAsync(host, ScenarioWorld.TenantA, "author", ScenarioSkills.ReportPackage());
        ScenarioIdentity member = Grant(host, "member", ScenarioIdentity.FullScopes);

        SseResult result = await host.StreamAsync(member, "combo-skill-mcp", "按报表 Skill 查 Carol 的订单");

        AssertCompleted(result, host);
        Assert.Contains("Call the orders tool", seen[0], StringComparison.Ordinal);
        Assert.Contains("\"customer\":\"Carol\",\"amount\":3000", seen[1], StringComparison.Ordinal);
        Assert.Equal("skill-mcp-done", result.Text);
        Assert.Equal("member-a", Assert.Single(orders.Calls).Credential);
    }

    [ScenarioFact]
    [Trait(CategoryTrait, Combined)]
    [Trait(IdTrait, "COMBO-05")]
    public async Task Scenario_Combined_UploadedFileStaysReadableAfterSwitchingTheModel()
    {
        const string content = "Q3 revenue was 42 million.\n";
        List<string> seen = [];
        async Task Respond(ModelCall call)
        {
            if (call.ToolResults.Length == 0)
            {
                await call.CallAsync(call.Tool("list_files"), new { });
            }
            else if (call.ToolResults.Length == 1)
            {
                seen.Add(ScenarioScripts.ToolText(call.LastToolResult));
                string fileId = JsonObject(seen[0]).GetProperty("files")[0].GetProperty("fileId").GetString()!;
                await call.CallAsync(call.Tool("read_file"), new { fileId });
            }
            else
            {
                seen.Add(ScenarioScripts.ToolText(call.LastToolResult));
                await call.TextAsync("file-read");
            }
        }
        await using ScenarioModel model = await ScenarioModel.StartAsync(Respond);
        await using ScenarioModel other = await ScenarioModel.StartAsync(Respond);
        await using ScenarioHost host = await StartFileHostAsync(model);
        host.World.AddModel(other.Profile(ScenarioWorld.TenantA, "profile-b", "fixture-b"));
        ScenarioIdentity member = Grant(host, "member", ScenarioIdentity.FullScopes);
        JsonElement uploaded = await host.UploadAsync(member, "revenue.txt", "text/plain", System.Text.Encoding.UTF8.GetBytes(content));
        string fileId = uploaded.GetProperty("fileId").GetString()!;

        AssertCompleted(await host.StreamAsync(member, "combo-file-model", "COMBO-05 first", fileIds: [fileId]), host);
        AssertCompleted(await host.StreamAsync(member, "combo-file-model", "COMBO-05 second", llmProfileId: "profile-b"), host);

        // 两轮各 2 个工具结果：换模型后文件仍按会话引用可见、可读，内容与上传字节一致。
        Assert.Equal(4, seen.Count);
        Assert.Equal(content, JsonObject(seen[1]).GetProperty("content").GetString());
        Assert.Equal(content, JsonObject(seen[3]).GetProperty("content").GetString());
        Assert.Equal(fileId, JsonObject(seen[2]).GetProperty("files")[0].GetProperty("fileId").GetString());
    }

    [ScenarioFact]
    [Trait(CategoryTrait, Combined)]
    [Trait(IdTrait, "COMBO-06")]
    public async Task Scenario_Combined_RevokingScopesMidWayRemovesOnlyTheAffectedCapabilities()
    {
        await using ScenarioMcpServer orders = await ScenarioMcpServer.StartAsync();
        await using ScenarioVectorStore store = await ScenarioVectorStore.StartAsync();
        SeedCommissionPolicies(store);
        string python = Environment.GetEnvironmentVariable("OPENAGENT_TEST_PYTHON") ?? "python3";
        string[]? offeredAfterRevocation = null;
        string? knowledgeAfterRevocation = null;
        async Task Respond(ModelCall call)
        {
            if (!call.LastUserText.Contains("AFTER-REVOCATION", StringComparison.Ordinal))
            {
                await RunReportSkillAsync(call, python);
                return;
            }
            offeredAfterRevocation = call.ToolNames.ToArray();
            if (call.ToolResults.Length == 0)
            {
                await call.CallAsync(call.Tool("search_knowledge_base"), new { query = "sales commission rate" });
                return;
            }
            knowledgeAfterRevocation = ScenarioScripts.ToolText(call.LastToolResult);
            await call.TextAsync("knowledge-only");
        }
        await using ScenarioModel model = await ScenarioModel.StartAsync(Respond);
        await using ScenarioHost host = await StartReportHostAsync(model, orders, store);
        ScenarioIdentity alice = Grant(host, "alice", ScenarioIdentity.FullScopes);
        AssertCompleted(await host.StreamAsync(alice, "combo-revocation-1", "生成佣金报表"), host);
        int filesBefore = host.World.FileAssets.Assets.Count;

        // 收回 MCP 与 Skill 的 scope：下一轮外部订单工具和报表 Skill 都不再下发，知识库照常可用。
        host.Identities.Replace(alice with
        {
            Scopes = "agent.execute model.invoke tool.use function.use tool.invoke function.invoke"
        });
        SseResult after = await host.StreamAsync(alice, "combo-revocation-2", "AFTER-REVOCATION 继续查政策");

        AssertCompleted(after, host);
        Assert.Equal("knowledge-only", after.Text);
        Assert.DoesNotContain(offeredAfterRevocation!, tool => tool.StartsWith("orders_", StringComparison.Ordinal));
        Assert.Contains("openagent_search_knowledge_base", offeredAfterRevocation!);
        Assert.Single(orders.Calls);
        Assert.Contains(PolicyA, knowledgeAfterRevocation!, StringComparison.Ordinal);
        Assert.Equal(filesBefore, host.World.FileAssets.Assets.Count);
        Assert.Empty(host.RecordAsync(ScenarioWorld.TenantA, "combo-revocation-2")!.Messages.Last(message => message.Role == "assistant").FileIds);
    }

    [ScenarioFact]
    [Trait(CategoryTrait, Combined)]
    [Trait(IdTrait, "COMBO-07")]
    public async Task Scenario_Combined_DependencyFailureProducesNoReportAndTheNextTurnRecovers()
    {
        await using ScenarioMcpServer orders = await ScenarioMcpServer.StartAsync();
        await using ScenarioVectorStore store = await ScenarioVectorStore.StartAsync();
        SeedCommissionPolicies(store);
        store.FailNextSearch = true;
        string python = Environment.GetEnvironmentVariable("OPENAGENT_TEST_PYTHON") ?? "python3";
        List<string> shellAndPublish = [];
        async Task Respond(ModelCall call)
        {
            if (call.ToolResults.Length is 3 or 4)
            {
                shellAndPublish.Add(ScenarioScripts.ToolText(call.LastToolResult));
            }
            await RunReportSkillAsync(call, python);
        }
        await using ScenarioModel model = await ScenarioModel.StartAsync(Respond);
        await using ScenarioHost host = await StartReportHostAsync(model, orders, store);
        ScenarioIdentity member = Grant(host, "member", ScenarioIdentity.FullScopes);

        SseResult degraded = await host.StreamAsync(member, "combo-outage", "生成佣金报表");
        SseResult recovered = await host.StreamAsync(member, "combo-recovered", "生成佣金报表");

        // 知识库故障被降级成“零结果”：脚本因缺少佣金比例而失败，发布步骤报错，整轮不产出任何报表文件。
        AssertCompleted(degraded, host);
        Assert.Contains("commission rate or orders are missing", shellAndPublish[0], StringComparison.Ordinal);
        Assert.Contains("error", shellAndPublish[1], StringComparison.OrdinalIgnoreCase);
        Assert.Empty(host.RecordAsync(ScenarioWorld.TenantA, "combo-outage")!.Messages.Last(message => message.Role == "assistant").FileIds);
        Assert.DoesNotContain(host.World.FileAssets.References, reference => reference.StartsWith("combo-outage:", StringComparison.Ordinal));
        Assert.Contains(host.Logs, entry => entry.Category.Contains("RagService", StringComparison.Ordinal));
        AssertCompleted(recovered, host);
        string fileId = Assert.Single(host.RecordAsync(ScenarioWorld.TenantA, "combo-recovered")!.Messages
            .Last(message => message.Role == "assistant").FileIds);
        (_, _, string csv) = await DownloadReportAsync(host, member, fileId, "combo-recovered");
        Assert.Equal("TOTAL,,0.05,300.00", ParseReport(csv)["TOTAL"]);
    }

    [ScenarioFact]
    [Trait(CategoryTrait, Combined)]
    [Trait(IdTrait, "COMBO-09")]
    public async Task Scenario_Combined_ConcurrentTenantsGetTheirOwnOrdersPoliciesAndReports()
    {
        await using ScenarioMcpServer orders = await ScenarioMcpServer.StartAsync();
        await using ScenarioVectorStore store = await ScenarioVectorStore.StartAsync();
        SeedCommissionPolicies(store);
        string python = Environment.GetEnvironmentVariable("OPENAGENT_TEST_PYTHON") ?? "python3";
        await using ScenarioModel model = await ScenarioModel.StartAsync(call => RunReportSkillAsync(call, python));
        await using ScenarioHost host = await StartReportHostAsync(model, orders, store);
        ScenarioIdentity alice = Grant(host, "alice", ScenarioIdentity.FullScopes);
        ScenarioIdentity bob = Grant(host, "bob", ScenarioIdentity.FullScopes, ScenarioWorld.TenantB);

        Task<SseResult> reportA = host.StreamAsync(alice, "combo-parallel-a", "生成佣金报表");
        Task<SseResult> reportB = host.StreamAsync(bob, "combo-parallel-b", "生成佣金报表");
        SseResult[] both = await Task.WhenAll(reportA, reportB);

        Assert.All(both, result => AssertCompleted(result, host));
        string fileIdA = Assert.Single(host.RecordAsync(ScenarioWorld.TenantA, "combo-parallel-a")!.Messages
            .Last(message => message.Role == "assistant").FileIds);
        string fileIdB = Assert.Single(host.RecordAsync(ScenarioWorld.TenantB, "combo-parallel-b")!.Messages
            .Last(message => message.Role == "assistant").FileIds);
        (_, _, string csvA) = await DownloadReportAsync(host, alice, fileIdA, "combo-parallel-a");
        (_, _, string csvB) = await DownloadReportAsync(host, bob, fileIdB, "combo-parallel-b");
        Assert.Equal("Alice,1000.00,0.05,50.00", ParseReport(csvA)["Alice"]);
        Assert.Equal("Alice,2000.00,0.08,160.00", ParseReport(csvB)["Alice"]);
        Assert.Equal("TOTAL,,0.05,300.00", ParseReport(csvA)["TOTAL"]);
        Assert.Equal("TOTAL,,0.08,480.00", ParseReport(csvB)["TOTAL"]);
        string[] credentials = ["member-a", "member-b"];
        Assert.Equal(credentials, orders.Calls.Select(call => call.Credential).Order(StringComparer.Ordinal).ToArray());
        string[] tenants = [ScenarioWorld.TenantA, ScenarioWorld.TenantB];
        Assert.Equal(tenants, store.Searches.Select(search => search.TenantFilter!).Order(StringComparer.Ordinal).ToArray());
    }
}
