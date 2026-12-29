using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>
/// RAG 场景：真实 RagService / RagRegistry / Qdrant 与 RagFlow 适配器 + 可控向量库服务，
/// 覆盖租户过滤、limit、空结果、异常降级、写入、ACL 与凭据解析。
/// </summary>
public sealed partial class OpenCodeSseTests
{
    private const string PolicyCollection = "commission-policies";

    /// <summary>两个租户的佣金政策落在同一个集合里，只靠平台下发的租户过滤隔离。</summary>
    private const string PolicyA = "Sales commission policy for tenant-a: the commission rate is 5% this quarter.";

    private const string PolicyB = "Sales commission policy for tenant-b: the commission rate is 8% this quarter.";

    private static RagInstanceConfig QdrantInstance(ScenarioVectorStore store, string id = "policy") => new()
    {
        Id = id, Name = id, Enabled = true, Type = RagAdapterType.Qdrant,
        ApiEndpoint = store.Endpoint, CollectionName = PolicyCollection, AgentIds = []
    };

    /// <summary>登记开启知识库的 Agent：Instance 直接写在 Agent 配置里。</summary>
    private static void EnableKnowledgeBase(ScenarioHost host, string tenantId, RagInstanceConfig instance) =>
        host.World.SeedAgent(tenantId, "default", config =>
        {
            config.OpenCode.DefaultLlmProfileId = "default-model";
            config.Rag = new RagConfig { Enabled = true, Instances = [instance] };
        });

    private static void SeedCommissionPolicies(ScenarioVectorStore store)
    {
        store.Seed(PolicyCollection, ScenarioWorld.TenantA, PolicyA);
        store.Seed(PolicyCollection, ScenarioWorld.TenantA, "Refund policy for tenant-a: refunds are approved within 5 days.");
        store.Seed(PolicyCollection, ScenarioWorld.TenantB, PolicyB);
        store.Seed(PolicyCollection, ScenarioWorld.TenantB, "Refund policy for tenant-b: refunds are approved within 9 days.");
    }

    [ScenarioTheory]
    [Trait("TestCategory", "rag"), Trait("Scenario", "RAG-01")]
    [InlineData(ScenarioWorld.TenantA, PolicyA, PolicyB)]
    [InlineData(ScenarioWorld.TenantB, PolicyB, PolicyA)]
    public async Task Scenario_Rag_SearchIsFilteredByTheCallersTenant(string tenantId, string own, string foreign)
    {
        await using ScenarioVectorStore store = await ScenarioVectorStore.StartAsync();
        SeedCommissionPolicies(store);
        string? seenByModel = null;
        await using ScenarioModel model = await ScenarioModel.StartAsync(
            CallExternalTool("search_knowledge_base", new { query = "sales commission rate", limit = 3 }, text => seenByModel = text));
        await using ScenarioHost host = await StartScenarioHostAsync(model, tenantId);
        EnableKnowledgeBase(host, tenantId, QdrantInstance(store));
        ScenarioIdentity member = Grant(host, "member", ScenarioIdentity.FullScopes, tenantId);

        SseResult result = await host.StreamAsync(member, "rag-tenant", "RAG-01");

        AssertCompleted(result, host);
        Assert.Equal("search_knowledge_base", result.Single("tool_result").GetProperty("toolName").GetString());
        Assert.Contains(own, seenByModel, StringComparison.Ordinal);
        Assert.DoesNotContain(foreign, seenByModel, StringComparison.Ordinal);
        // 平台把调用方租户写进检索过滤条件；可控向量库按该条件过滤后才返回结果。
        ScenarioSearchRequest search = Assert.Single(store.Searches);
        Assert.Equal(PolicyCollection, search.Collection);
        Assert.Equal(tenantId, search.TenantFilter);
    }

    [ScenarioTheory]
    [Trait("TestCategory", "rag"), Trait("Scenario", "RAG-03")]
    [InlineData(null, 2)]
    [InlineData(1, 1)]
    public async Task Scenario_Rag_LimitControlsTheNumberOfExcerpts(int? limit, int expected)
    {
        await using ScenarioVectorStore store = await ScenarioVectorStore.StartAsync();
        SeedCommissionPolicies(store);
        string? seenByModel = null;
        var arguments = new System.Collections.Generic.Dictionary<string, object?> { ["query"] = "policy" };
        if (limit is not null)
        {
            arguments["limit"] = limit;
        }
        await using ScenarioModel model = await ScenarioModel.StartAsync(
            CallExternalTool("search_knowledge_base", arguments, text => seenByModel = text));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        EnableKnowledgeBase(host, ScenarioWorld.TenantA, QdrantInstance(store));
        ScenarioIdentity member = Grant(host, "member");

        AssertCompleted(await host.StreamAsync(member, "rag-limit", "RAG-03"), host);

        int excerpts = seenByModel!.Split('\n').Count(line => System.Text.RegularExpressions.Regex.IsMatch(line, @"^\d+\. "));
        Assert.Equal(expected, excerpts);
        Assert.Equal(limit ?? 3, Assert.Single(store.Searches).Limit);
    }

    [ScenarioTheory]
    [Trait("TestCategory", "rag"), Trait("Scenario", "RAG-04")]
    [InlineData("no-documents")]
    [InlineData("acl")]
    public async Task Scenario_Rag_NoAccessibleDocumentsYieldsAnExplicitEmptyAnswer(string reason)
    {
        await using ScenarioVectorStore store = await ScenarioVectorStore.StartAsync();
        SeedCommissionPolicies(store);
        string? seenByModel = null;
        await using ScenarioModel model = await ScenarioModel.StartAsync(
            CallExternalTool("search_knowledge_base", new { query = "sales commission rate" }, text => seenByModel = text));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        RagInstanceConfig instance = QdrantInstance(store);
        if (reason == "no-documents")
        {
            instance.CollectionName = "empty-collection";
        }
        if (reason == "acl")
        {
            // 知识库只对 tenant-b 开放：tenant-a 的用户在服务层就被过滤，根本不会触达向量库。
            instance.AllowedTenantIds = [ScenarioWorld.TenantB];
        }
        EnableKnowledgeBase(host, ScenarioWorld.TenantA, instance);
        ScenarioIdentity member = Grant(host, "member");

        SseResult result = await host.StreamAsync(member, "rag-empty-" + reason, "RAG-04");

        AssertCompleted(result, host);
        Assert.Equal("No relevant information found in knowledge base.", seenByModel!);
        Assert.Equal(reason == "no-documents" ? 1 : 0, store.Searches.Count);
    }

    [ScenarioFact]
    [Trait("TestCategory", "rag"), Trait("Scenario", "RAG-05")]
    public async Task Scenario_Rag_RetrievalFailureDegradesToEmptyResultWithAWarning()
    {
        await using ScenarioVectorStore store = await ScenarioVectorStore.StartAsync();
        SeedCommissionPolicies(store);
        store.FailNextSearch = true;
        string? seenByModel = null;
        await using ScenarioModel model = await ScenarioModel.StartAsync(
            CallExternalTool("search_knowledge_base", new { query = "sales commission rate" }, text => seenByModel = text));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        EnableKnowledgeBase(host, ScenarioWorld.TenantA, QdrantInstance(store));
        ScenarioIdentity member = Grant(host, "member");

        SseResult result = await host.StreamAsync(member, "rag-failure", "RAG-05");

        AssertCompleted(result, host);
        // 检索失败降级为“零结果”而不是让整轮失败，并且留下可诊断的告警；远端错误正文不外泄。
        Assert.Equal("No relevant information found in knowledge base.", seenByModel!);
        Assert.Contains(host.Logs, entry => entry.Level == LogLevel.Warning && entry.Category.Contains("RagService", StringComparison.Ordinal));
        Assert.DoesNotContain("vector-store-down-secret", result.Body, StringComparison.Ordinal);
    }

    [ScenarioFact]
    [Trait("TestCategory", "rag"), Trait("Scenario", "RAG-06")]
    public async Task Scenario_Rag_IndexedDocumentsBecomeSearchableWithinTheirTenant()
    {
        await using ScenarioVectorStore store = await ScenarioVectorStore.StartAsync();
        string? seenByModel = null;
        await using ScenarioModel model = await ScenarioModel.StartAsync(
            CallExternalTool("search_knowledge_base", new { query = "travel expense" }, text => seenByModel = text));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        RagInstanceConfig instance = QdrantInstance(store);
        EnableKnowledgeBase(host, ScenarioWorld.TenantA, instance);
        ScenarioIdentity member = Grant(host, "member");

        // 写入走真实 RagService：按调用方身份补 tenant_id / indexed_by 元数据后交给适配器。
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        IRagService rag = scope.ServiceProvider.GetRequiredService<IRagService>();
        AgentUserContext writer = new() { UserId = "member", TenantId = ScenarioWorld.TenantA };
        await rag.IndexDocumentAsync("Travel expenses are reimbursed within 10 business days.", new Dictionary<string, object> { ["source"] = "handbook" },
            null, new RagConfig { Enabled = true, Instances = [instance] }, writer);

        AssertCompleted(await host.StreamAsync(member, "rag-write", "RAG-06"), host);

        Assert.Contains("10 business days", seenByModel, StringComparison.Ordinal);
        Assert.Equal(PolicyCollection + ":1", Assert.Single(store.Writes));
        Assert.Equal(ScenarioWorld.TenantA, Assert.Single(store.Searches).TenantFilter);
        Assert.Empty(host.World.FileAssets.Assets);
    }

    [ScenarioFact]
    [Trait("TestCategory", "rag"), Trait("Scenario", "RAG-07")]
    public async Task Scenario_Rag_DisabledAgentDoesNotExposeTheKnowledgeBaseTool()
    {
        await using ScenarioVectorStore store = await ScenarioVectorStore.StartAsync();
        string[]? offered = null;
        await using ScenarioModel model = await ScenarioModel.StartAsync(call =>
        {
            offered = call.ToolNames.ToArray();
            return call.TextAsync("no-knowledge-base");
        });
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        ScenarioIdentity member = Grant(host, "member");

        AssertCompleted(await host.StreamAsync(member, "rag-disabled", "RAG-07"), host);

        Assert.DoesNotContain(offered!, tool => tool.EndsWith("search_knowledge_base", StringComparison.Ordinal));
        Assert.Empty(store.Searches);
    }

    [ScenarioFact]
    [Trait("TestCategory", "rag"), Trait("Scenario", "RAG-08")]
    public async Task Scenario_Rag_MissingQueryIsRejectedWithAnActionableErrorEnvelope()
    {
        await using ScenarioVectorStore store = await ScenarioVectorStore.StartAsync();
        string? seenByModel = null;
        await using ScenarioModel model = await ScenarioModel.StartAsync(
            CallExternalTool("search_knowledge_base", new { query = "" }, text => seenByModel = text));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        EnableKnowledgeBase(host, ScenarioWorld.TenantA, QdrantInstance(store));
        ScenarioIdentity member = Grant(host, "member");

        SseResult result = await host.StreamAsync(member, "rag-invalid", "RAG-08");

        AssertCompleted(result, host);
        Assert.Contains("invalid_arguments", seenByModel!, StringComparison.Ordinal);
        Assert.Empty(store.Searches);
    }

    [ScenarioTheory]
    [Trait("TestCategory", "rag"), Trait("Scenario", "RAG-09")]
    [InlineData(ScenarioWorld.TenantA, "kb-a", PolicyA)]
    [InlineData(ScenarioWorld.TenantB, "kb-b", PolicyB)]
    public async Task Scenario_Rag_RagFlowAdapterIsolatesTenantsByKnowledgeBase(string tenantId, string dataset, string expected)
    {
        await using ScenarioVectorStore store = await ScenarioVectorStore.StartAsync();
        store.SeedFlow("kb-a", PolicyA);
        store.SeedFlow("kb-b", PolicyB);
        string? seenByModel = null;
        await using ScenarioModel model = await ScenarioModel.StartAsync(
            CallExternalTool("search_knowledge_base", new { query = "sales commission rate", limit = 2 }, text => seenByModel = text));
        await using ScenarioHost host = await StartScenarioHostAsync(model, tenantId);
        EnableKnowledgeBase(host, tenantId, new RagInstanceConfig
        {
            Id = "flow", Name = "flow", Enabled = true, Type = RagAdapterType.RagFlow,
            ApiEndpoint = store.Endpoint + "/ragflow", CollectionName = dataset, AgentIds = []
        });
        ScenarioIdentity member = Grant(host, "member", ScenarioIdentity.FullScopes, tenantId);

        bool ToolOffered() => model.Requests.Any(request =>
            request.Body.TryGetProperty("tools", out JsonElement tools)
            && tools.ValueKind == JsonValueKind.Array
            && tools.EnumerateArray().Any(tool =>
                tool.TryGetProperty("function", out JsonElement function)
                && function.TryGetProperty("name", out JsonElement name)
                && name.GetString() is { } toolName
                && (toolName == "search_knowledge_base" || toolName.EndsWith("_search_knowledge_base", StringComparison.Ordinal))));

        SseResult result = await host.StreamAsync(member, "rag-flow", "RAG-09");
        if (!ToolOffered())
        {
            // OpenCode 对 MCP 工具连接只有 2 秒启动宽限；分片并行冷启动偶尔超限，首轮模型请求不会携带平台工具。
            // 该轮不会触达知识库工具；MCP 连接完成后在同一会话重试一轮，仍缺工具则由下方断言判失败，不跳过覆盖。
            seenByModel = null;
            result = await host.StreamAsync(member, "rag-flow", "RAG-09");
        }
        AssertCompleted(result, host);
        Assert.True(ToolOffered(), "OpenCode did not offer search_knowledge_base: " + host.Diagnostics(result));

        Assert.Contains(expected, seenByModel, StringComparison.Ordinal);
        ScenarioFlowSearch search = Assert.Single(store.FlowSearches);
        Assert.Equal(dataset, search.Dataset);
        Assert.Equal("sales commission rate", search.Question);
        Assert.Equal(2, search.TopK);
    }

    [ScenarioFact]
    [Trait("TestCategory", "rag"), Trait("Scenario", "RAG-11")]
    public async Task Scenario_Rag_RegistryInstanceResolvesItsSecretReferenceBeforeSearching()
    {
        await using ScenarioVectorStore store = await ScenarioVectorStore.StartAsync();
        store.Seed("secure-policies", ScenarioWorld.TenantA, PolicyA);
        string? seenByModel = null;
        await using ScenarioModel model = await ScenarioModel.StartAsync(
            CallExternalTool("search_knowledge_base", new { query = "commission" }, text => seenByModel = text));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        // 凭据以受保护引用登记在注册表里；运行时由平台按租户解析，不进入 Agent 配置。
        host.World.Rag.Register(new RagInstanceConfig
        {
            Id = "shared-policy", Name = "shared-policy", Enabled = true, Type = RagAdapterType.Qdrant,
            ApiEndpoint = store.Endpoint, CollectionName = "secure-policies",
            ApiKeySecretRef = await host.World.Secrets.ProtectAsync(ScenarioWorld.TenantA, "rag-secret-key")
        });
        host.World.SeedAgent(ScenarioWorld.TenantA, "default", config =>
        {
            config.OpenCode.DefaultLlmProfileId = "default-model";
            config.Rag = new RagConfig { Enabled = true, EnabledRagInstanceIds = ["shared-policy"] };
        });
        ScenarioIdentity member = Grant(host, "member");

        AssertCompleted(await host.StreamAsync(member, "rag-registry", "RAG-11"), host);

        Assert.Contains(PolicyA, seenByModel, StringComparison.Ordinal);
        ScenarioSearchRequest search = Assert.Single(store.Searches);
        Assert.Equal("secure-policies", search.Collection);
        Assert.Equal("rag-secret-key", store.ApiKeys.Last());
        Assert.DoesNotContain("rag-secret-key", JsonSerializer.Serialize(host.World.Agents
            .GetAsync(ScenarioWorld.TenantA, "default").GetAwaiter().GetResult()!.Config.Rag), StringComparison.Ordinal);
    }
}
