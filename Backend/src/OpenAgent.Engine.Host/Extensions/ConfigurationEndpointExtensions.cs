using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;
using OpenAgent.Contracts.Rag;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Config;
using OpenAgent.Engine.Host.Endpoints;
using OpenAgent.Engine.Host.Endpoints.Admin;
using OpenAgent.Engine.Host.Endpoints.Admin.Agents;
using OpenAgent.Engine.Host.Endpoints.Admin.Models;
using OpenAgent.Engine.Host.Endpoints.Admin.Mcp;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Hosting.Errors;

namespace OpenAgent.Engine.Host.Extensions;

/// <summary>
/// /api/v1/admin 下的配置管理端点汇总门面（MCP / RAG / LLM / Agent 配置），统一迁移为
/// Minimal API + TypedResults。由设置访问过滤器统一鉴权。MCP/LLM/Agent 子域归
/// Endpoints/Admin/{Mcp,Models,Agents}；RAG 端点按任务范围限制保持现状，留在本文件。
/// </summary>
internal static class ConfigurationEndpointExtensions
{
    private const string AdminRagTag = "Admin RAG";

    public static IEndpointConventionBuilder MapConfigurationEndpoints(
        this IEndpointRouteBuilder endpoints,
        string pattern = "/api/v1/admin")
    {
        RouteGroupBuilder group = endpoints.MapGroup(pattern).RequireAuthorization();

        group.MapMcpConfigurationEndpoints();
        MapRagEndpoints(group);
        group.MapLlmConfigurationEndpoints();
        group.MapAgentConfigurationEndpoints();

        return group;
    }

    private static void MapRagEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/rag", GetRagAsync)
            .WithName("GetRagConfig")
            .WithTags(AdminRagTag);

        group.MapGet("/rag/instances", ListRagInstancesAsync)
            .WithName("ListRagInstances")
            .WithTags(AdminRagTag);

        group.MapPut("/rag/{id}", SaveRagAsync)
            .WithName("SaveRagInstance")
            .WithTags(AdminRagTag);

        group.MapPut("/rag/{id}/agents", SetRagAgentsAsync)
            .WithName("SetRagAgents")
            .WithTags(AdminRagTag);

        group.MapDelete("/rag/{id}", DeleteRagAsync)
            .WithName("DeleteRagInstance")
            .WithTags(AdminRagTag);

        group.MapPost("/rag/test-connection", TestRagAsync)
            .WithName("TestRagConnection")
            .WithTags(AdminRagTag);
    }

    // RAG 实例内嵌在各 Agent 配置里；这里按 Agent 汇总当前用户有权限的 Agent 的全部实例。
    private static async Task<Results<Ok<IReadOnlyList<AgentRagInstance>>, ProblemHttpResult>> ListRagInstancesAsync(
        [FromServices] IAgentConfigRepository agentConfigs,
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        string tenantId = RequireTenant(context);
        AccessScope scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
        List<AgentRagInstance> instances = [];
        foreach (AgentConfigEntity entity in await agentConfigs.ListAsync(tenantId, cancellationToken).ConfigureAwait(false))
        {
            bool canEditSource = scope.Accessible.Contains(entity.AgentId);
            foreach (var instance in entity.Config.Rag.Instances)
            {
                var owners = instance.AgentIds ?? [entity.AgentId];
                if (!OwnershipRules.IsVisible(owners, scope.Accessible)) continue;
                var visible = ConfigurationRedactor.RedactRag(instance);
                if (instance.AgentIds == null && !entity.Config.Rag.Enabled)
                    visible.Enabled = false;
                visible.AgentIds = [.. OwnershipRules.VisibleOwners(owners, scope.Accessible)];
                // 可调用共享资源，但不泄露无权管理的存储 Agent。
                instances.Add(new AgentRagInstance(canEditSource ? entity.AgentId : string.Empty, visible,
                    canEditSource && owners.All(scope.Accessible.Contains) ? entity.CurrentVersion : null));
            }
        }
        return TypedResults.Ok<IReadOnlyList<AgentRagInstance>>(instances);
    }

    private static async Task<Results<Ok<AgentRagInstance>, ProblemHttpResult>> SetRagAgentsAsync(
        string id, [FromQuery] string agentId, [FromBody] RagBindingRequest request,
        [FromServices] IAgentConfigRepository agentConfigs, [FromServices] ConfigurationService configuration,
        [FromServices] ResourceOwnership ownership, [FromServices] IRoleAccessStore roles,
        HttpContext context, CancellationToken cancellationToken)
    {
        string tenantId = RequireTenant(context);
        var scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
        if (!scope.Accessible.Contains(agentId)) return AgentNotFound(context, agentId);
        var source = await agentConfigs.GetAsync(tenantId, agentId, cancellationToken).ConfigureAwait(false);
        var instance = source?.Config.Rag.Instances.FirstOrDefault(item =>
            string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
        if (source == null || instance == null || !OwnershipRules.IsVisible(instance.AgentIds, scope.Accessible))
            return TypedResults.Problem(AgentProblemDetails.NotFound("未找到 RAG 实例。", context));
        if (instance.AgentIds?.Any(owner => !scope.Accessible.Contains(owner)) == true)
            return AgentAccess.Forbidden(context);
        if (request.AgentIds == null || request.AgentIds.Any(owner => !scope.Accessible.Contains(owner))
            || string.IsNullOrWhiteSpace(request.SourceVersion))
            return TypedResults.Problem(AgentProblemDetails.Invalid("请选择可管理的 Agent 并提供来源版本。", context));
        if (!string.Equals(source.CurrentVersion, request.SourceVersion, StringComparison.Ordinal))
            return RagVersionConflict(context);
        // 旧配置受源 Agent 的总开关约束。改成显式绑定时保留原先的停用效果。
        if (instance.AgentIds == null && !source.Config.Rag.Enabled)
            instance.Enabled = false;
        instance.AgentIds = [.. request.AgentIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        var saved = await configuration.SaveStoredAgentAsync(source, request.SourceVersion, cancellationToken)
            .ConfigureAwait(false);
        return saved == null ? RagVersionConflict(context)
            : TypedResults.Ok(new AgentRagInstance(agentId, ConfigurationRedactor.RedactRag(instance), saved.CurrentVersion));
    }

    private static ProblemHttpResult RagVersionConflict(HttpContext context) =>
        TypedResults.Problem(AgentProblemDetails.Conflict("RAG 所在的 Agent 配置已更新，请刷新后重试。", context));

    private static async Task<Results<Ok<RagConfig>, ProblemHttpResult>> GetRagAsync(
        [FromQuery] string agentId,
        [FromServices] ConfigurationService configuration,
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        string tenantId = RequireTenant(context);
        var scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
        if (!scope.Accessible.Contains(agentId))
            return AgentNotFound(context, agentId);
        var config = await configuration.GetConfigAsync(agentId, tenantId, cancellationToken).ConfigureAwait(false);
        if (config == null) return AgentNotFound(context, agentId);
        var rag = config.Rag;
        rag.Instances = rag.Instances.Select(ConfigurationRedactor.RedactRag).ToList();
        foreach (var item in rag.Instances)
            item.AgentIds = [.. OwnershipRules.VisibleOwners(item.AgentIds ?? [agentId], scope.Accessible)];
        return TypedResults.Ok(rag);
    }

    private static async Task<Results<Ok<RagInstanceConfig>, ProblemHttpResult>> SaveRagAsync(
        string id,
        [FromQuery] string agentId,
        [FromBody] RagInstanceConfig instance,
        [FromServices] ConfigurationService configuration,
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        string tenantId = RequireTenant(context);
        var scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
        if (!scope.Accessible.Contains(agentId))
            return AgentNotFound(context, agentId);
        AgentConfigEntity? existing = await configuration
            .GetAgentAsync(agentId, tenantId, cancellationToken).ConfigureAwait(false);
        if (existing == null)
            return AgentNotFound(context, agentId);
        instance.Id = id;
        RagInstanceConfig? current = existing.Config.Rag.Instances.FirstOrDefault(item =>
            string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
        if (current?.AgentIds?.Any(owner => !scope.Accessible.Contains(owner)) == true)
            return AgentAccess.Forbidden(context);
        instance.AgentIds ??= current?.AgentIds ?? (current == null ? [] : [agentId]);
        if (instance.AgentIds.Any(owner => !scope.Accessible.Contains(owner)))
            return TypedResults.Problem(AgentProblemDetails.Invalid("请选择可管理的 Agent。", context));
        instance.AgentIds = instance.AgentIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (current != null && (string.IsNullOrWhiteSpace(instance.ApiKey)
            || instance.ApiKey.StartsWith("***", StringComparison.Ordinal)))
        {
            instance.ApiKey = current.ApiKey;
            if (string.IsNullOrWhiteSpace(instance.ApiKeySecretRef))
                instance.ApiKeySecretRef = current.ApiKeySecretRef;
        }
        int index = existing.Config.Rag.Instances.FindIndex(item =>
            string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
        if (index >= 0) existing.Config.Rag.Instances[index] = instance;
        else existing.Config.Rag.Instances.Add(instance);
        existing.Config.Rag.EnabledRagInstanceIds.RemoveAll(value => string.Equals(value, id, StringComparison.OrdinalIgnoreCase));
        AgentConfigEntity? saved = await configuration.SaveAgentAsync(
            agentId, tenantId, existing, context.Request.Headers.IfMatch.FirstOrDefault(), cancellationToken)
            .ConfigureAwait(false);
        return saved == null
            ? TypedResults.Problem(AgentProblemDetails.Conflict(
                "The agent configuration changed concurrently. Retry with a fresh If-Match version.", context))
            : TypedResults.Ok(ConfigurationRedactor.RedactRag(instance));
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteRagAsync(
        string id,
        [FromQuery] string agentId,
        [FromServices] ConfigurationService configuration,
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        string tenantId = RequireTenant(context);
        var scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
        if (!scope.Accessible.Contains(agentId))
            return AgentNotFound(context, agentId);
        AgentConfigEntity? existing = await configuration
            .GetAgentAsync(agentId, tenantId, cancellationToken).ConfigureAwait(false);
        if (existing == null)
            return AgentNotFound(context, agentId);
        if (existing.Config.Rag.Instances.Any(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase)
            && item.AgentIds?.Any(owner => !scope.Accessible.Contains(owner)) == true))
            return AgentAccess.Forbidden(context);
        int removed = existing.Config.Rag.Instances.RemoveAll(item =>
            string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
        if (removed == 0)
            return TypedResults.Problem(AgentProblemDetails.NotFound(
                $"RAG instance '{id}' was not found on agent '{agentId}'.", context));
        existing.Config.Rag.EnabledRagInstanceIds.RemoveAll(instanceId =>
            string.Equals(instanceId, id, StringComparison.OrdinalIgnoreCase));
        AgentConfigEntity? saved = await configuration.SaveAgentAsync(
            agentId, tenantId, existing, context.Request.Headers.IfMatch.FirstOrDefault(), cancellationToken)
            .ConfigureAwait(false);
        return saved == null
            ? TypedResults.Problem(AgentProblemDetails.Conflict(
                "The agent configuration changed concurrently. Retry with a fresh If-Match version.", context))
            : TypedResults.NoContent();
    }

    private static async Task<Results<Ok<RagConnectionTestResult>, ProblemHttpResult>> TestRagAsync(
        [FromServices] IHttpClientFactory httpClientFactory,
        [FromServices] IAgentSecretResolver secrets,
        [FromBody] RagInstanceConfig instance,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(instance.ApiEndpoint))
            return TypedResults.Ok(new RagConnectionTestResult
            {
                Error = "RAG endpoint is required.",
                TraceId = context.GetAgentRequest().TraceId
            });
        if (string.IsNullOrWhiteSpace(instance.ApiKey)
            && !string.IsNullOrWhiteSpace(instance.ApiKeySecretRef))
        {
            instance.ApiKey = await secrets.ResolveAsync(
                RequireTenant(context), instance.ApiKeySecretRef, cancellationToken).ConfigureAwait(false) ?? string.Empty;
        }
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using HttpRequestMessage httpRequest = new(HttpMethod.Get, instance.ApiEndpoint);
            if (!string.IsNullOrWhiteSpace(instance.ApiKey))
                httpRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", instance.ApiKey);
            using HttpResponseMessage response = await httpClientFactory.CreateClient(ConfigurationProbeClient.Name)
                .SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            return TypedResults.Ok(new RagConnectionTestResult
            {
                Success = response.IsSuccessStatusCode,
                Connected = true,
                StatusCode = (int)response.StatusCode,
                LatencyMs = stopwatch.ElapsedMilliseconds,
                Error = response.IsSuccessStatusCode ? null : $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}",
                TraceId = context.GetAgentRequest().TraceId
            });
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            stopwatch.Stop();
            return TypedResults.Ok(new RagConnectionTestResult
            {
                Success = false,
                Connected = false,
                LatencyMs = stopwatch.ElapsedMilliseconds,
                Error = exception.Message,
                TraceId = context.GetAgentRequest().TraceId
            });
        }
    }

    private static ProblemHttpResult AgentNotFound(HttpContext context, string agentId) =>
        TypedResults.Problem(AgentProblemDetails.NotFound($"Agent '{agentId}' was not found.", context));

    private static string RequireTenant(HttpContext context) =>
        AgentEndpointRequestMapper.RequireTenant(context);
}
