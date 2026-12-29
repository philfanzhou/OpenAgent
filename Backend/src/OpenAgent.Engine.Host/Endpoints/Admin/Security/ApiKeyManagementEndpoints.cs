using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Hosting.Errors;
using OpenAgent.Engine.Hosting.Security;
using OpenAgent.Framework.Security;

namespace OpenAgent.Engine.Host.Endpoints.Admin.Security;

/// <summary>
/// /api/v1/admin/api-keys — 第三方 API Key 管理（列出 / 创建 / 查看 / 启停 / 删除）。
/// 明文 Key 按租户加密存储，管理员可随时回看（内部平台）。
/// 吊销为软删除（IsEnabled=false）。分组已要求平台管理员。
/// </summary>
internal static class ApiKeyManagementEndpoints
{
    private const string Tag = "Admin API Keys";

    internal sealed record ApiKeyView(
        string ApiKeyId, string Name, string UserId, string TenantId, string? Username,
        string Scopes, string Roles, bool IsEnabled, DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt);

    internal sealed record CreateApiKeyRequest(
        string Name, string? UserId = null, string? Username = null, string? Scopes = null,
        string? Roles = null, int? ExpiresInDays = null);

    internal sealed record CreateApiKeyResponse(ApiKeyView Key, string PlainKey, string Usage);

    internal sealed record ApiKeyDetailResponse(string ApiKeyId, string PlainKey);

    internal sealed record SetEnabledRequest(bool IsEnabled);

    /// <summary>分页列表响应：当前页 + 过滤后总数 + 分页上限，前端据此渲染分页器和"已达上限"状态。</summary>
    internal sealed record ApiKeyPageResponse(
        IReadOnlyList<ApiKeyView> Items, int Total, int Page, int PageSize, int MaxPages, int Limit);

    internal static void MapApiKeyManagementEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/api-keys", ListAsync).WithTags(Tag).WithName("ListApiKeys");
        group.MapPost("/api-keys", CreateAsync).WithTags(Tag).WithName("CreateApiKey");
        group.MapGet("/api-keys/{id}", GetAsync).WithTags(Tag).WithName("GetApiKey");
        group.MapPut("/api-keys/{id}/enabled", SetEnabledAsync).WithTags(Tag).WithName("SetApiKeyEnabled");
        group.MapDelete("/api-keys/{id}", DeleteAsync).WithTags(Tag).WithName("DeleteApiKey");
    }

    private static ApiKeyView View(ApiKeyRecord r) => new(
        r.ApiKeyId, r.Name, r.UserId, r.TenantId, r.Username, r.Scopes, r.Roles,
        r.IsEnabled, r.CreatedAt, r.ExpiresAt);

    private static async Task<Ok<ApiKeyPageResponse>> ListAsync(
        [FromServices] IApiKeyManagementStore store,
        [FromQuery] string? tenantId,
        [FromQuery] string? name,
        [FromQuery] string? userId,
        [FromQuery] string? scopes,
        [FromQuery] string? status,
        [FromQuery] DateTimeOffset? createdFrom,
        [FromQuery] DateTimeOffset? createdTo,
        [FromQuery] string? expired,
        [FromQuery] int? page,
        HttpContext context,
        CancellationToken ct)
    {
        // 非管理员看不到跨租户；管理员可按 tenantId 过滤。默认取当前租户。
        string tenant = tenantId ?? TenantIdentityResolver.ResolveClaimsOnly(context.User) ?? "";
        bool? isEnabled = status?.Trim().ToLowerInvariant() switch
        {
            "enabled" or "active" => true,
            "disabled" or "revoked" => false,
            _ => null
        };
        ExpiredFilter expiredFilter = expired?.Trim().ToLowerInvariant() switch
        {
            "never" => ExpiredFilter.Never,
            "active" => ExpiredFilter.Active,
            "expired" => ExpiredFilter.Expired,
            _ => ExpiredFilter.Any
        };
        ApiKeyPage result = await store.ListAsync(new ApiKeyQuery(
            TenantId: tenant, Name: name, UserId: userId, Scopes: scopes, IsEnabled: isEnabled,
            CreatedFrom: createdFrom, CreatedTo: createdTo, Expired: expiredFilter,
            Page: page ?? 1, PageSize: EfApiKeyManagementStore.DefaultPageSize), ct).ConfigureAwait(false);
        return TypedResults.Ok(new ApiKeyPageResponse(
            result.Items.Select(View).ToList(), result.Total,
            Page: Math.Clamp(page ?? 1, 1, EfApiKeyManagementStore.MaxPages),
            PageSize: EfApiKeyManagementStore.DefaultPageSize,
            MaxPages: EfApiKeyManagementStore.MaxPages,
            Limit: EfApiKeyManagementStore.MaxKeysPerTenant));
    }

    private static async Task<Results<Created<CreateApiKeyResponse>, ProblemHttpResult>> CreateAsync(
        [FromBody] CreateApiKeyRequest request,
        [FromServices] IApiKeyManagementStore store,
        HttpContext context,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim().Length > 256)
            return TypedResults.Problem(AgentProblemDetails.Invalid("Name is required (max 256 chars).", context));
        string? tenant = TenantIdentityResolver.ResolveClaimsOnly(context.User);
        if (string.IsNullOrWhiteSpace(tenant))
            return TypedResults.Problem(AgentProblemDetails.Invalid("Tenant could not be resolved from the current user.", context));
        if (request.ExpiresInDays is < 1 or > 3650)
            return TypedResults.Problem(AgentProblemDetails.Invalid("ExpiresInDays must be between 1 and 3650.", context));

        ApiKeyRecord record;
        string plain;
        try
        {
            (record, plain) = await store.CreateAsync(new ApiKeyRecordSpec(
                request.Name, tenant, request.UserId, request.Username, request.Scopes, request.Roles, request.ExpiresInDays), ct)
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException e) when (e.Message.Contains("the limit is", StringComparison.Ordinal))
        {
            // 每租户 200 上限：分页最多 20 页 × 每页 10 条，超出则拒绝（409），提示先清理旧 Key。
            return TypedResults.Problem(AgentProblemDetails.Conflict(e.Message, context));
        }
        string usage = $"Authorization: Bearer {plain}";
        return TypedResults.Created($"/api/v1/admin/api-keys/{record.ApiKeyId}",
            new CreateApiKeyResponse(View(record), plain, usage));
    }

    private static async Task<Results<Ok<ApiKeyView>, ProblemHttpResult>> SetEnabledAsync(
        string id, [FromBody] SetEnabledRequest request,
        [FromServices] IApiKeyManagementStore store, HttpContext context, CancellationToken ct)
    {
        ApiKeyRecord? r = await store.SetEnabledAsync(id, request.IsEnabled, ct).ConfigureAwait(false);
        return r == null
            ? TypedResults.Problem(AgentProblemDetails.NotFound($"API key '{id}' was not found.", context))
            : TypedResults.Ok(View(r));
    }

    private static async Task<Results<Ok<ApiKeyDetailResponse>, ProblemHttpResult>> GetAsync(
        string id, [FromServices] IApiKeyManagementStore store, HttpContext context, CancellationToken ct)
    {
        string? plain = await store.GetPlainKeyAsync(id, ct).ConfigureAwait(false);
        if (plain is null)
            return TypedResults.Problem(AgentProblemDetails.NotFound($"API key '{id}' was not found or has no recoverable plaintext.", context));
        return TypedResults.Ok(new ApiKeyDetailResponse(id, plain));
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteAsync(
        string id, [FromServices] IApiKeyManagementStore store, HttpContext context, CancellationToken ct)
    {
        bool removed = await store.DeleteAsync(id, ct).ConfigureAwait(false);
        return removed ? TypedResults.NoContent()
            : TypedResults.Problem(AgentProblemDetails.NotFound($"API key '{id}' was not found.", context));
    }
}
