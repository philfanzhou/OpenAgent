using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>向量库收到的一次检索请求：集合、过滤条件与 top_k。</summary>
internal sealed record ScenarioSearchRequest(string Collection, string? TenantFilter, int Limit);

/// <summary>RAGFlow 兼容接口收到的一次检索：知识库、问题、top_k 与 Authorization 头。</summary>
internal sealed record ScenarioFlowSearch(string Dataset, string Question, int TopK, string? Authorization);

/// <summary>
/// 可控的向量库服务：按 Qdrant REST 的 points/search 与 points 写入接口工作，
/// 严格按请求里的 filter.must 过滤 payload（真实 Qdrant 的语义）。平台适配器若没有带租户过滤，
/// 这里就会把其他租户的文档一并返回——场景据此断言租户隔离。
/// </summary>
internal sealed class ScenarioVectorStore : IAsyncDisposable
{
    private readonly WebApplication _app;

    private ScenarioVectorStore(WebApplication app) => _app = app;

    internal ConcurrentQueue<ScenarioSearchRequest> Searches { get; } = new();

    internal ConcurrentQueue<string> Writes { get; } = new();

    /// <summary>各次请求携带的 api-key 头（Qdrant 鉴权）。</summary>
    internal ConcurrentQueue<string> ApiKeys { get; } = new();

    /// <summary>下一次检索直接返回 500（模拟向量库故障）。</summary>
    internal volatile bool FailNextSearch;

    internal string Endpoint { get; private set; } = string.Empty;

    private readonly List<(string Collection, string TenantId, string Content)> _documents = [];

    private readonly List<(string Dataset, string Content)> _flow = [];

    internal ConcurrentQueue<ScenarioFlowSearch> FlowSearches { get; } = new();

    /// <summary>写入 RAGFlow 知识库（dataset）的一条文档。</summary>
    internal void SeedFlow(string dataset, string content)
    {
        lock (_flow)
        {
            _flow.Add((dataset, content));
        }
    }

    internal static async Task<ScenarioVectorStore> StartAsync()
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0));
        WebApplication app = builder.Build();
        ScenarioVectorStore store = new(app);
        app.MapPost("/collections/{collection}/points/search", async (string collection, HttpContext context) =>
        {
            using JsonDocument document = await JsonDocument.ParseAsync(context.Request.Body);
            JsonElement root = document.RootElement;
            store.ApiKeys.Enqueue(context.Request.Headers["api-key"].ToString());
            if (store.FailNextSearch)
            {
                store.FailNextSearch = false;
                return Results.Json(new { status = new { error = "internal", message = "vector-store-down-secret" } }, statusCode: 500);
            }
            string? tenant = root.TryGetProperty("filter", out JsonElement filter) && filter.ValueKind == JsonValueKind.Object
                && filter.TryGetProperty("must", out JsonElement must)
                ? must.EnumerateArray()
                    .Where(condition => condition.GetProperty("key").GetString() == "tenant_id")
                    .Select(condition => condition.GetProperty("match").GetProperty("value").ToString())
                    .SingleOrDefault()
                : null;
            int limit = root.TryGetProperty("limit", out JsonElement topK) ? topK.GetInt32() : 10;
            store.Searches.Enqueue(new ScenarioSearchRequest(collection, tenant, limit));
            lock (store._documents)
            {
                return Results.Json(new
                {
                    result = store._documents
                        .Where(item => item.Collection == collection
                            // 未带过滤时返回全集：这样“平台漏发租户过滤”会被场景直接看见。
                            && (tenant is null || item.TenantId == tenant))
                        .Select((item, index) => new
                        {
                            id = index + 1,
                            score = 1d / (index + 2),
                            payload = new { content = item.Content, tenant_id = item.TenantId }
                        })
                        .Take(limit).ToArray()
                });
            }
        });
        app.MapPost("/collections/{collection}/points", async (string collection, HttpContext context) =>
        {
            using JsonDocument document = await JsonDocument.ParseAsync(context.Request.Body);
            int written = 0;
            foreach (JsonElement point in document.RootElement.GetProperty("points").EnumerateArray())
            {
                JsonElement payload = point.GetProperty("payload");
                lock (store._documents)
                {
                    store._documents.Add((collection, payload.GetProperty("tenant_id").ToString(),
                        payload.GetProperty("content").ToString()!));
                }
                written++;
            }
            store.Writes.Enqueue($"{collection}:{written}");
            return Results.Json(new { result = new { acknowledged = true, operation_id = store.Writes.Count }, status = "ok" });
        });
        // RAGFlow 兼容接口：按 dataset（知识库）分区，不接收租户过滤——隔离依赖每个租户使用自己的知识库。
        app.MapPost("/ragflow/api/v1/retrieval", async (HttpContext context) =>
        {
            using JsonDocument document = await JsonDocument.ParseAsync(context.Request.Body);
            JsonElement root = document.RootElement;
            string dataset = root.GetProperty("dataset_ids")[0].ToString();
            int topK = root.GetProperty("top_k").GetInt32();
            store.FlowSearches.Enqueue(new ScenarioFlowSearch(dataset, root.GetProperty("question").ToString(), topK,
                context.Request.Headers.Authorization.ToString()));
            lock (store._flow)
            {
                return Results.Json(new
                {
                    code = 0,
                    data = new
                    {
                        chunks = store._flow.Where(item => item.Dataset == dataset)
                            .Select(item => new { id = Guid.NewGuid().ToString("N"), content = item.Content, similarity = 0.97 })
                            .Take(topK).ToArray()
                    }
                });
            }
        });
        await app.StartAsync();
        store.Endpoint = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return store;
    }

    /// <summary>写入一条带租户标记的知识文档（佣金政策等）。</summary>
    internal void Seed(string collection, string tenantId, string content)
    {
        lock (_documents)
        {
            _documents.Add((collection, tenantId, content));
        }
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}
