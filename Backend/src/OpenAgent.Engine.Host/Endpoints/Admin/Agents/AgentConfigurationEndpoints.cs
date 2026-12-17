using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Config;
using OpenAgent.Engine.Host.Endpoints;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Hosting.Errors;

namespace OpenAgent.Engine.Host.Endpoints.Admin.Agents;

internal static class AgentConfigurationEndpoints
{
    internal static void MapAgentConfigurationEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/agents", ListAgentsAsync)
            .WithName("ListAgentConfigs")
            .WithTags("Admin Agents");

        group.MapGet("/agents/{agentId}", GetAgentAsync)
            .WithName("GetAgentConfig")
            .WithTags("Admin Agents");

        group.MapPut("/agents/{agentId}/config", SaveAgentAsync)
            .WithName("SaveAgentConfig")
            .WithTags("Admin Agents");
    }

    // 与聊天目录一致：当前用户无权限的 Agent 不出现在管理列表里。
    private static async Task<Ok<IReadOnlyList<AgentSummary>>> ListAgentsAsync(
        [FromServices] ConfigurationService configuration,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        string tenantId = RequireTenant(context);
        IReadOnlyList<AgentSummary> agents = await configuration
            .ListAgentsAsync(tenantId, cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyList<string> denied = await roles.FindDeniedAgentsAsync(
            tenantId, context.GetAgentRequest().User.SsoIdentity, agents.Select(agent => agent.AgentId).ToArray(),
            cancellationToken).ConfigureAwait(false);
        HashSet<string> deniedIds = [.. denied];
        return TypedResults.Ok<IReadOnlyList<AgentSummary>>(agents.Where(agent => !deniedIds.Contains(agent.AgentId)).ToArray());
    }

    private static async Task<Results<Ok<AgentConfigEntity>, ProblemHttpResult>> GetAgentAsync(
        string agentId,
        [FromServices] ConfigurationService configuration,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        string tenantId = RequireTenant(context);
        AgentConfigEntity? entity = await configuration
            .GetAgentAsync(agentId, tenantId, cancellationToken)
            .ConfigureAwait(false);
        // 无权限的 Agent 与不存在同样返回 404，不泄露其配置。
        if (entity == null || await IsDeniedAsync(roles, context, tenantId, agentId, cancellationToken).ConfigureAwait(false))
            return AgentNotFound(context, agentId);
        return TypedResults.Ok(ConfigurationRedactor.Redact(entity));
    }

    private static async Task<Results<Ok<AgentConfigEntity>, ProblemHttpResult>> SaveAgentAsync(
        [FromServices] ISkillCatalog skillCatalog,
        [FromServices] ConfigurationService configuration,
        [FromServices] IRoleAccessStore roles,
        string agentId,
        [FromBody] AgentConfigEntity entity,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        string tenantId = RequireTenant(context);
        AgentConfigEntity? existing = await configuration
            .GetAgentAsync(agentId, tenantId, cancellationToken)
            .ConfigureAwait(false);
        if (existing != null
            && await IsDeniedAsync(roles, context, tenantId, agentId, cancellationToken).ConfigureAwait(false))
            return AgentNotFound(context, agentId);
        if (!string.IsNullOrWhiteSpace(entity.TenantId)
            && !string.Equals(entity.TenantId, tenantId, StringComparison.Ordinal))
            return Forbidden(context, "agent.config.write");
        entity.TenantId = tenantId;
        entity.Config.TenantId = tenantId;
        // OpenCode 内嵌模型的密钥在响应中已脱敏：保存时空值/掩码不覆盖已存密钥。
        if (entity.Config.OpenCode.Model is { } openCodeModel
            && existing?.Config.OpenCode.Model is { } storedModel
            && string.IsNullOrWhiteSpace(openCodeModel.ApiKey))
        {
            openCodeModel.ApiKey = storedModel.ApiKey;
        }
        if (await ValidateDefaultModelAsync(entity, configuration, tenantId, context, cancellationToken).ConfigureAwait(false)
            is { } problem)
            return problem;
        foreach (SkillInstanceConfig skill in entity.Config.Skills.Instances)
        {
            if (!string.IsNullOrWhiteSpace(skill.TenantId)
                && !string.Equals(skill.TenantId, tenantId, StringComparison.Ordinal))
                return Forbidden(context, "agent.config.write");
            skill.TenantId = tenantId;
        }
        foreach (string skillId in entity.Config.Skills.EnabledSkills)
        {
            bool isEmbedded = entity.Config.Skills.Instances.Any(skill =>
                string.Equals(skill.Id, skillId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(skill.Name, skillId, StringComparison.OrdinalIgnoreCase));
            if (isEmbedded)
                continue;

            SkillInstanceConfig? packageSkill = await skillCatalog.GetAsync(
                tenantId,
                skillId,
                cancellationToken).ConfigureAwait(false);
            if (packageSkill == null)
                return TypedResults.Problem(AgentProblemDetails.Invalid(
                    $"Skill '{skillId}' is not available to this tenant.", context));
        }
        AgentConfigEntity merged = MergeSecrets(existing, entity);
        AgentConfigEntity? saved = await configuration.SaveAgentAsync(
            agentId,
            tenantId,
            merged,
            context.Request.Headers.IfMatch.FirstOrDefault() ?? entity.CurrentVersion,
            cancellationToken).ConfigureAwait(false);
        return saved == null
            ? TypedResults.Problem(AgentProblemDetails.Conflict(
                "The agent configuration changed concurrently. Retry with a fresh If-Match version.", context))
            : TypedResults.Ok(ConfigurationRedactor.Redact(saved));
    }

    // 默认模型连接必须存在于本租户；引用悬空只可能来自直接调用 API，执行时会回落到内嵌模型。
    private static async Task<ProblemHttpResult?> ValidateDefaultModelAsync(
        AgentConfigEntity entity,
        ConfigurationService configuration,
        string tenantId,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        string? profileId = entity.Config.OpenCode.DefaultLlmProfileId;
        if (string.IsNullOrWhiteSpace(profileId))
        {
            entity.Config.OpenCode.DefaultLlmProfileId = null;
            return null;
        }
        LlmProviderProfile? profile = await configuration.GetAsync(tenantId, profileId, cancellationToken)
            .ConfigureAwait(false);
        return profile == null
            ? TypedResults.Problem(AgentProblemDetails.Invalid(
                $"Default model profile '{profileId}' was not found.", context))
            : null;
    }

    private static async Task<bool> IsDeniedAsync(
        IRoleAccessStore roles,
        HttpContext context,
        string tenantId,
        string agentId,
        CancellationToken cancellationToken) =>
        (await roles.FindDeniedAgentsAsync(
            tenantId, context.GetAgentRequest().User.SsoIdentity, [agentId], cancellationToken).ConfigureAwait(false))
        .Count > 0;

    private static ProblemHttpResult AgentNotFound(HttpContext context, string agentId) =>
        TypedResults.Problem(AgentProblemDetails.NotFound($"Agent '{agentId}' was not found.", context));

    private static ProblemHttpResult Forbidden(HttpContext context, string requiredScope) =>
        TypedResults.Problem(AgentProblemDetails.PermissionDenied(
            $"Access denied due to insufficient permissions. Missing required scope: {requiredScope}.", context));

    private static string RequireTenant(HttpContext context) =>
        AgentEndpointRequestMapper.RequireTenant(context);

    private static AgentConfigEntity MergeSecrets(
        AgentConfigEntity? existing,
        AgentConfigEntity requested)
    {
        foreach (RagInstanceConfig requestedRag in requested.Config.Rag.Instances)
        {
            RagInstanceConfig? existingRag = existing?.Config.Rag.Instances.FirstOrDefault(item =>
                string.Equals(item.Id, requestedRag.Id, StringComparison.OrdinalIgnoreCase));
            if (existingRag != null && (string.IsNullOrWhiteSpace(requestedRag.ApiKey)
                || requestedRag.ApiKey.StartsWith("***", StringComparison.Ordinal)))
            {
                requestedRag.ApiKey = existingRag.ApiKey;
                if (string.IsNullOrWhiteSpace(requestedRag.ApiKeySecretRef))
                    requestedRag.ApiKeySecretRef = existingRag.ApiKeySecretRef;
            }
        }

        return requested;
    }
}
