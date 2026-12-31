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
/// /api/v1/admin/api-keys — 第三方 API Key 管理。每租户只保留一个 Key：
/// 页面直接展示它的全部信息与调用方式；已有启用中的 Key 时拒绝再创建（吊销后可重建）。
/// 明文 Key 按租户加密存储，管理员可随时回看（内部平台）。吊销为软删除（IsEnabled=false）。
/// 分组已要求平台管理员。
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

    /// <summary>页面所需的全部信息一次给齐：Key 元数据、明文、调用方式、是否可新建。</summary>
    internal sealed record ApiKeyResponse(
        ApiKeyView? Key, string? PlainKey, string? Usage, bool CanCreate);

    internal sealed record CreateApiKeyResponse(ApiKeyView Key, string PlainKey, string Usage);

    internal sealed record SetEnabledRequest(bool IsEnabled);

    internal static void MapApiKeyManagementEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/api-keys", GetAsync).WithTags(Tag).WithName("GetApiKey");
        group.MapPost("/api-keys", CreateAsync).WithTags(Tag).WithName("CreateApiKey");
        group.MapPut("/api-keys/{id}/enabled", SetEnabledAsync).WithTags(Tag).WithName("SetApiKeyEnabled");
        group.MapDelete("/api-keys/{id}", DeleteAsync).WithTags(Tag).WithName("DeleteApiKey");
    }

    private static ApiKeyView View(ApiKeyRecord r) => new(
        r.ApiKeyId, r.Name, r.UserId, r.TenantId, r.Username, r.Scopes, r.Roles,
        r.IsEnabled, r.CreatedAt, r.ExpiresAt);

    private static async Task<Results<Ok<ApiKeyResponse>, ProblemHttpResult>> GetAsync(
        [FromQuery] string? tenantId,
        [FromServices] IApiKeyManagementStore store, HttpContext context, CancellationToken ct)
    {
        string tenant = AgentEndpointRequestMapper.RequireTenant(context);
        // The key is always the caller's own; an explicit foreign tenantId is rejected rather than ignored.
        if (!string.IsNullOrWhiteSpace(tenantId) && tenantId != tenant)
            return AgentAccess.Forbidden(context);
        ApiKeyRecord? record = await store.GetAsync(tenant, ct).ConfigureAwait(false);
        if (record is null)
            return TypedResults.Ok(new ApiKeyResponse(null, null, null, CanCreate: true));
        string? plain = await store.GetPlainKeyAsync(tenant, record.ApiKeyId, ct).ConfigureAwait(false);
        return TypedResults.Ok(new ApiKeyResponse(
            View(record), plain, plain is null ? null : $"Authorization: Bearer {plain}",
            CanCreate: !record.IsEnabled));
    }

    private static async Task<Results<Created<CreateApiKeyResponse>, ProblemHttpResult>> CreateAsync(
        [FromBody] CreateApiKeyRequest request,
        [FromServices] IApiKeyManagementStore store,
        [FromServices] IOptions<AgentAuthenticationOptions> authentication,
        [FromServices] IAgentConfigProvider agents,
        [FromServices] IRoleAccessStore roles,
        [FromServices] AgentAccessPolicy policy,
        HttpContext context, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim().Length > 256)
            return TypedResults.Problem(AgentProblemDetails.Invalid("Name is required (max 256 chars).", context));
        string? tenant = TenantIdentityResolver.ResolveClaimsOnly(context.User);
        if (string.IsNullOrWhiteSpace(tenant))
            return TypedResults.Problem(AgentProblemDetails.Invalid("Tenant could not be resolved from the current user.", context));
        if (request.ExpiresInDays is < 1 or > 3650)
            return TypedResults.Problem(AgentProblemDetails.Invalid("ExpiresInDays must be between 1 and 3650.", context));

        string[] scopes = (request.Scopes ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!ChannelScopes.TryRead(scopes, out var bounds))
            return TypedResults.Problem(AgentProblemDetails.Invalid(
                "Use channel.sso with one channel.agent:<id> and one channel.domain:<domain>.", context));
        if (scopes.Contains(ChannelScopes.Permission))
        {
            var auth = authentication.Value;
            if (auth.Mode != AgentAuthenticationMode.JwtBearer
                || string.IsNullOrWhiteSpace(auth.Authority) || RoleAccessIdentity.Read(context.User)?.Issuer != auth.Authority)
                return TypedResults.Problem(AgentProblemDetails.Invalid(
                    "Sign in through the configured SSO issuer.", context));
            if (!scopes.Contains("agent.execute") || !scopes.Contains("model.invoke")
                || scopes.Contains("agent.admin", StringComparer.OrdinalIgnoreCase) || !string.IsNullOrWhiteSpace(request.Roles))
                return TypedResults.Problem(AgentProblemDetails.Invalid(
                    "channel.sso requires agent.execute and model.invoke, without roles or agent.admin.", context));
            if (bounds == null && !policy.RestrictServices)
                return TypedResults.Problem(AgentProblemDetails.Invalid(
                    "Specify channel.agent:<id> and channel.domain:<domain> when static service restrictions are off.", context));
            if (bounds != null)
            {
                var catalog = await agents.ListAgentsAsync(tenant, ct).ConfigureAwait(false);
                var visible = await AgentAccess.FilterAsync(context, roles, catalog, ct).ConfigureAwait(false);
                if (!visible.Any(a => a.AgentId == bounds.Agent && (a.HasEmbeddedModel || !string.IsNullOrWhiteSpace(a.DefaultLlmProfileId)))
                    || policy.Delegates.Any(rule => rule.Agent.Equals(bounds.Agent, StringComparison.OrdinalIgnoreCase)))
                    return TypedResults.Problem(AgentProblemDetails.Invalid(
                        "Select an accessible, non-delegated Agent with a configured model.", context));
            }
        }

        ApiKeyRecord record;
        string plain;
        try
        {
            (record, plain) = await store.CreateAsync(new ApiKeyRecordSpec(
                request.Name, tenant, request.UserId, request.Username, request.Scopes, request.Roles, request.ExpiresInDays), ct)
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException e) when (e.Message.Contains("already has an API key", StringComparison.Ordinal))
        {
            return TypedResults.Problem(AgentProblemDetails.Conflict(e.Message, context));
        }
        string usage = $"Authorization: Bearer {plain}";
        // The tenant's key is a singleton: Location is the collection root (GET returns it in full).
        return TypedResults.Created("/api/v1/admin/api-keys",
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

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteAsync(
        string id, [FromServices] IApiKeyManagementStore store, HttpContext context, CancellationToken ct)
    {
        bool removed = await store.DeleteAsync(AgentEndpointRequestMapper.RequireTenant(context), id, ct).ConfigureAwait(false);
        return removed ? TypedResults.NoContent()
            : TypedResults.Problem(AgentProblemDetails.NotFound($"API key '{id}' was not found.", context));
    }
}
