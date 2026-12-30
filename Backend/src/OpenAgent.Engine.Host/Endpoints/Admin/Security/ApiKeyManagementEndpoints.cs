using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Host.Security;
using OpenAgent.Engine.Hosting.Authentication;
using OpenAgent.Engine.Hosting.Errors;
using OpenAgent.Engine.Hosting.Security;
using OpenAgent.Framework.Security;

namespace OpenAgent.Engine.Host.Endpoints.Admin.Security;

/// <summary>
/// /api/v1/admin/api-keys — 第三方 API Key 管理（列出 / 创建 / 查看 / 启停 / 删除）。
/// 普通 Key 的明文按租户加密，渠道 Key 仅在创建时返回一次。
/// 吊销为软删除（IsEnabled=false）。分组已要求平台管理员。
/// </summary>
internal static class ApiKeyManagementEndpoints
{
    private const string Tag = "Admin API Keys";

    internal sealed record ApiKeyView(
        string ApiKeyId, string Name, string UserId, string TenantId, string? Username,
        string Scopes, string Roles, bool IsEnabled, DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt, ChannelKeyPolicy? Channel);

    internal sealed record CreateApiKeyRequest(
        string Name, string? UserId = null, string? Username = null, string? Scopes = null,
        string? Roles = null, int? ExpiresInDays = null);

    internal sealed record CreateChannelKeyRequest(
        string AllowedDomain, string AgentId = "default", string Name = "ChannelWorker",
        bool AllowFiles = true, int? ExpiresInDays = null);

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
        group.MapPost("/api-keys/channel", CreateChannelAsync).WithTags(Tag).WithName("CreateChannelApiKey");
        group.MapGet("/api-keys/{id}", GetAsync).WithTags(Tag).WithName("GetApiKey");
        group.MapPut("/api-keys/{id}/enabled", SetEnabledAsync).WithTags(Tag).WithName("SetApiKeyEnabled");
        group.MapDelete("/api-keys/{id}", DeleteAsync).WithTags(Tag).WithName("DeleteApiKey");
    }

    private static ApiKeyView View(ApiKeyRecord r) => new(
        r.ApiKeyId, r.Name, r.UserId, r.TenantId, r.Username, r.Scopes, r.Roles,
        r.IsEnabled, r.CreatedAt, r.ExpiresAt, r.Channel);

    private static async Task<Results<Ok<ApiKeyPageResponse>, ProblemHttpResult>> ListAsync(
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
        string tenant = AgentEndpointRequestMapper.RequireTenant(context);
        if (!string.IsNullOrWhiteSpace(tenantId) && tenantId != tenant)
            return AgentAccess.Forbidden(context);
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

    private static async Task<Results<Created<CreateApiKeyResponse>, ProblemHttpResult>> CreateChannelAsync(
        [FromBody] CreateChannelKeyRequest request,
        [FromServices] IApiKeyManagementStore store,
        [FromServices] IOptions<AgentAuthenticationOptions> authentication,
        [FromServices] IAgentConfigProvider agents,
        [FromServices] IRoleAccessStore roles,
        [FromServices] AgentAccessPolicy policy,
        HttpContext context, CancellationToken ct)
    {
        var auth = authentication.Value;
        string? tenant = TenantIdentityResolver.ResolveClaimsOnly(context.User);
        string? issuer = RoleAccessIdentity.Read(context.User)?.Issuer;
        if (auth.Mode != AgentAuthenticationMode.JwtBearer || !auth.EnableApiKey
            || string.IsNullOrWhiteSpace(tenant) || string.IsNullOrWhiteSpace(issuer) || issuer != auth.Authority)
            return TypedResults.Problem(AgentProblemDetails.Invalid(
                "Channel keys require API key authentication and an administrator signed in through the configured SSO issuer.", context));

        string domain = request.AllowedDomain?.Trim().ToLowerInvariant() ?? "";
        string agent = request.AgentId?.Trim() ?? "";
        if (domain.Length > 253 || !Regex.IsMatch(domain,
            @"\A(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9][a-z0-9-]{0,62}\z"))
            return TypedResults.Problem(AgentProblemDetails.Invalid("Specify one corporate email domain without @ or wildcards.", context));
        if (!Regex.IsMatch(agent, @"\A[a-zA-Z0-9_][a-zA-Z0-9_.:-]{0,127}\z"))
            return TypedResults.Problem(AgentProblemDetails.Invalid("Invalid channel Agent ID.", context));

        var catalog = await agents.ListAgentsAsync(tenant, ct).ConfigureAwait(false);
        var visible = await AgentAccess.FilterAsync(context, roles, catalog, ct).ConfigureAwait(false);
        if (!visible.Any(a => a.AgentId == agent && (a.HasEmbeddedModel || !string.IsNullOrWhiteSpace(a.DefaultLlmProfileId)))
            || policy.Delegates.Any(rule => rule.Agent.Equals(agent, StringComparison.OrdinalIgnoreCase)))
            return TypedResults.Problem(AgentProblemDetails.Invalid("Select an accessible, non-delegated Agent with a configured model.", context));

        string scopes = "channel.sso agent.execute model.invoke conversation.read conversation.write";
        if (request.AllowFiles) scopes += " file.read file.write";
        var key = new CreateApiKeyRequest(request.Name, $"channel-{Guid.NewGuid():N}", Scopes: scopes,
            ExpiresInDays: request.ExpiresInDays);
        return await IssueAsync(key, new ChannelKeyPolicy(agent, domain, issuer), store, context, ct).ConfigureAwait(false);
    }

    private static Task<Results<Created<CreateApiKeyResponse>, ProblemHttpResult>> CreateAsync(
        [FromBody] CreateApiKeyRequest request,
        [FromServices] IApiKeyManagementStore store,
        HttpContext context, CancellationToken ct) => IssueAsync(request, null, store, context, ct);

    private static async Task<Results<Created<CreateApiKeyResponse>, ProblemHttpResult>> IssueAsync(
        CreateApiKeyRequest request, ChannelKeyPolicy? channel, IApiKeyManagementStore store,
        HttpContext context, CancellationToken ct)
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
                request.Name, tenant, request.UserId, request.Username, request.Scopes, request.Roles, request.ExpiresInDays, channel), ct)
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException e) when (e.Message.Contains("the limit is", StringComparison.Ordinal))
        {
            return TypedResults.Problem(AgentProblemDetails.Conflict(e.Message, context));
        }
        string usage = channel == null ? $"Authorization: Bearer {plain}" : "Store plainKey in OpenAgent__ApiKey. It is shown only once.";
        return TypedResults.Created($"/api/v1/admin/api-keys/{record.ApiKeyId}",
            new CreateApiKeyResponse(View(record), plain, usage));
    }

    private static async Task<Results<Ok<ApiKeyView>, ProblemHttpResult>> SetEnabledAsync(
        string id, [FromBody] SetEnabledRequest request,
        [FromServices] IApiKeyManagementStore store, HttpContext context, CancellationToken ct)
    {
        ApiKeyRecord? r = await store.SetEnabledAsync(AgentEndpointRequestMapper.RequireTenant(context), id, request.IsEnabled, ct).ConfigureAwait(false);
        return r == null
            ? TypedResults.Problem(AgentProblemDetails.NotFound($"API key '{id}' was not found.", context))
            : TypedResults.Ok(View(r));
    }

    private static async Task<Results<Ok<ApiKeyDetailResponse>, ProblemHttpResult>> GetAsync(
        string id, [FromServices] IApiKeyManagementStore store, HttpContext context, CancellationToken ct)
    {
        string? plain = await store.GetPlainKeyAsync(AgentEndpointRequestMapper.RequireTenant(context), id, ct).ConfigureAwait(false);
        if (plain is null)
            return TypedResults.Problem(AgentProblemDetails.NotFound($"API key '{id}' was not found or has no recoverable plaintext.", context));
        return TypedResults.Ok(new ApiKeyDetailResponse(id, plain));
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteAsync(
        string id, [FromServices] IApiKeyManagementStore store, HttpContext context, CancellationToken ct)
    {
        bool removed = await store.DeleteAsync(AgentEndpointRequestMapper.RequireTenant(context), id, ct).ConfigureAwait(false);
        return removed ? TypedResults.NoContent()
            : TypedResults.Problem(AgentProblemDetails.NotFound($"API key '{id}' was not found.", context));
    }
}
