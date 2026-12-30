using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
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
    private const string AdminAgentsTag = "Admin Agents";

    internal static void MapAgentConfigurationEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/agents", ListAgentsAsync)
            .WithName("ListAgentConfigs")
            .WithTags(AdminAgentsTag);

        group.MapGet("/agents/{agentId}", GetAgentAsync)
            .WithName("GetAgentConfig")
            .WithTags(AdminAgentsTag);

        group.MapPut("/agents/{agentId}/config", SaveAgentAsync)
            .WithName("SaveAgentConfig")
            .WithTags(AdminAgentsTag);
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
        return TypedResults.Ok(await AgentAccess.FilterAsync(context, roles, agents, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<Results<Ok<AgentConfigEntity>, ProblemHttpResult>> GetAgentAsync(
        string agentId,
        [FromServices] IAgentConfigRepository agents,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        string tenantId = RequireTenant(context);
        AgentConfigEntity? entity = await agents
            .GetAsync(tenantId, agentId, cancellationToken)
            .ConfigureAwait(false);
        // 无权限的 Agent 与不存在同样返回 404，不泄露其配置。
        if (entity == null || await IsDeniedAsync(roles, context, tenantId, agentId, cancellationToken).ConfigureAwait(false))
            return AgentNotFound(context, agentId);
        return TypedResults.Ok(await RedactAsync(entity, context, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<Results<Ok<AgentConfigEntity>, ProblemHttpResult>> SaveAgentAsync(
        [FromServices] IAgentConfigRepository agents,
        [FromServices] ResourceOwnership ownership,
        [FromServices] ConfigurationService configuration,
        [FromServices] IRoleAccessStore roles,
        string agentId,
        [FromBody] AgentConfigEntity entity,
        [FromQuery] bool? createOnly,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        string tenantId = RequireTenant(context);
        AgentConfigEntity? existing = await agents
            .GetAsync(tenantId, agentId, cancellationToken)
            .ConfigureAwait(false);
        if (existing != null
            && await IsDeniedAsync(roles, context, tenantId, agentId, cancellationToken).ConfigureAwait(false))
            return AgentNotFound(context, agentId);
        if (!string.IsNullOrWhiteSpace(entity.TenantId)
            && !string.Equals(entity.TenantId, tenantId, StringComparison.Ordinal))
            return AgentAccess.Forbidden(context);
        if (createOnly == true && existing != null)
            return TypedResults.Problem(AgentProblemDetails.Conflict("Agent ID 已存在，请更换 ID 或编辑已有 Agent。", context));
        if (!Enum.IsDefined(entity.Status))
            return TypedResults.Problem(AgentProblemDetails.Invalid("发布状态只能是草稿、待审核或已发布。", context));
        if (entity.Config.Mcp.Servers.Any(item => item.Token != null || item.TokenHeader != null))
            return TypedResults.Problem(AgentProblemDetails.Invalid("请在 MCP 配置中管理 Token。", context));
        // 保留资源定义时必须按读取它们的版本写入，旧客户端省略版本也不能覆盖并发修改。
        var expected = context.Request.Headers.IfMatch.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(expected)) expected = entity.CurrentVersion;
        if (!string.IsNullOrWhiteSpace(expected) && expected != existing?.CurrentVersion)
            return VersionConflict(context);
        // 选用清单只能引用当前 Agent 可用的资源，不允许通过整体保存改写资源定义或旧归属。
        var prior = existing?.Config;
        var visible = existing == null ? new AgentConfigEntity { TenantId = tenantId, AgentId = agentId }
            : ConfigurationRedactor.Redact(existing);
        var submitted = entity.Config;
        var view = visible.Config;
        view.Mcp.SelectedServerIds = Normalize(submitted.Mcp.SelectedServerIds, existing == null, StringComparer.OrdinalIgnoreCase);
        view.Skills.SelectedSkillIds = Normalize(submitted.Skills.SelectedSkillIds, existing == null, StringComparer.OrdinalIgnoreCase);
        view.Rag.SelectedInstanceKeys = Normalize(submitted.Rag.SelectedInstanceKeys, existing == null, StringComparer.Ordinal);
        if (!await ownership.FilterAgentResourcesAsync(visible, cancellationToken).ConfigureAwait(false))
            return TypedResults.Problem(AgentProblemDetails.Invalid("所选资源已不存在或不在当前 Agent 的可用范围内，请刷新后重试。", context));

        static (string Name, string Url) Key(McpServerConfig server) => (server.Name, server.Url);
        if (submitted.Mcp.EnabledServerIds.Except(view.Mcp.EnabledServerIds, StringComparer.OrdinalIgnoreCase).Any()
            || submitted.Mcp.Servers.Select(Key).Except(view.Mcp.Servers.Select(Key)).Any()
            || submitted.Skills.EnabledSkills.Except(view.Skills.EnabledSkills, StringComparer.OrdinalIgnoreCase).Any()
            || submitted.Skills.Instances.Select(item => item.Id)
                .Except(view.Skills.Instances.Select(item => item.Id), StringComparer.OrdinalIgnoreCase).Any())
            return TypedResults.Problem(AgentProblemDetails.Invalid("请在对应的资源配置中修改定义和可用范围。", context));

        // 旧客户端或未编辑的类别可能不传字段。保留已存选用，只有显式 [] 才清空。
        submitted.Mcp = new McpConfig
        {
            SelectedServerIds = view.Mcp.SelectedServerIds ?? prior?.Mcp.SelectedServerIds,
            EnabledServerIds = prior?.Mcp.EnabledServerIds ?? [],
            Servers = prior?.Mcp.Servers ?? []
        };
        submitted.Skills = new SkillsConfig
        {
            SelectedSkillIds = view.Skills.SelectedSkillIds ?? prior?.Skills.SelectedSkillIds,
            EnabledSkills = prior?.Skills.EnabledSkills ?? [],
            Instances = prior?.Skills.Instances ?? []
        };
        submitted.Rag = new RagConfig
        {
            SelectedInstanceKeys = view.Rag.SelectedInstanceKeys ?? prior?.Rag.SelectedInstanceKeys,
            Enabled = prior?.Rag.Enabled ?? false,
            EnabledRagInstanceIds = prior?.Rag.EnabledRagInstanceIds ?? [],
            Instances = prior?.Rag.Instances ?? []
        };
        entity.TenantId = tenantId;
        entity.Config.TenantId = tenantId;
        if (entity.Config.OpenCode.Model is { } inline && !Enum.IsDefined(inline.Modality))
            return TypedResults.Problem(AgentProblemDetails.Invalid("内嵌模型的输入模态无效。", context));
        // OpenCode 内嵌模型的密钥在响应中已脱敏：保存时空值/掩码不覆盖已存密钥。
        if (entity.Config.OpenCode.Model is { } openCodeModel
            && ConfigurationService.IsKeyPlaceholder(openCodeModel.ApiKey))
        {
            var stored = existing?.Config.OpenCode.Model;
            if (stored != null && !ConfigurationService.CanReuseModelKey(stored.ApiKey, stored.Endpoint, openCodeModel.Endpoint))
                return TypedResults.Problem(AgentProblemDetails.Invalid(ConfigurationService.EndpointKeyError, context));
            openCodeModel.ApiKey = stored?.ApiKey ?? string.Empty;
        }
        if (await ValidateDefaultModelAsync(entity, configuration, tenantId, context, cancellationToken).ConfigureAwait(false)
            is { } problem)
            return problem;
        // 旧客户端更新其他字段时可能不回传此项。显式 [] 才解除所有生图绑定。
        if (entity.Config.OpenCode.ImageModels is not { } bindings)
        {
            entity.Config.OpenCode.ImageModels = existing?.Config.OpenCode.ImageModels;
        }
        else
        {
            if (!ImageModelBinding.AreValid(bindings))
                return TypedResults.Problem(AgentProblemDetails.Invalid(
                    "生图连接和尺寸不可为空或重复，每项最多 16 个。尺寸格式为宽x高，单边不超过 4096。", context));
            foreach (ImageModelBinding binding in bindings)
            {
                LlmProviderProfile? image = await configuration.GetAsync(tenantId, binding.ProfileId, cancellationToken)
                    .ConfigureAwait(false);
                if (image == null || image.TenantId != tenantId || !image.Format.IsImageGeneration())
                    return TypedResults.Problem(AgentProblemDetails.Invalid(
                        $"请选择当前租户的生图连接，连接 '{binding.ProfileId}' 不可用。", context));
            }
        }
        AgentConfigEntity? saved = await configuration.SaveAgentAsync(
            agentId,
            tenantId,
            entity,
            existing?.CurrentVersion,
            cancellationToken).ConfigureAwait(false);
        return saved == null
            ? VersionConflict(context)
            : TypedResults.Ok(await RedactAsync(saved, context, cancellationToken).ConfigureAwait(false));
    }

    private static ProblemHttpResult VersionConflict(HttpContext context) =>
        TypedResults.Problem(AgentProblemDetails.Conflict(
            "The agent configuration changed concurrently. Retry with a fresh If-Match version.", context));

    private static List<string>? Normalize(List<string>? selected, bool creating, StringComparer comparer) =>
        selected == null ? (creating ? [] : null) : [.. selected.Distinct(comparer)];

    private static async Task<AgentConfigEntity> RedactAsync(
        AgentConfigEntity entity, HttpContext context, CancellationToken cancellationToken)
    {
        var response = ConfigurationRedactor.Redact(entity);
        await context.RequestServices.GetRequiredService<ResourceOwnership>()
            .FilterAgentResourcesAsync(response, cancellationToken).ConfigureAwait(false);
        return response;
    }

    // 默认模型连接必须存在于本租户；引用悬空只可能来自直接调用 API，执行时会回落到内嵌模型。
    private static async Task<ProblemHttpResult?> ValidateDefaultModelAsync(
        AgentConfigEntity entity,
        ConfigurationService configuration,
        string tenantId,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (entity.Config.OpenCode.Model?.Format.IsImageGeneration() == true)
            return TypedResults.Problem(AgentProblemDetails.Invalid(
                "图片生成连接不能用作内嵌聊天模型。", context));
        string? profileId = entity.Config.OpenCode.DefaultLlmProfileId;
        if (string.IsNullOrWhiteSpace(profileId))
        {
            entity.Config.OpenCode.DefaultLlmProfileId = null;
            return null;
        }
        LlmProviderProfile? profile = await configuration.GetAsync(tenantId, profileId, cancellationToken)
            .ConfigureAwait(false);
        if (profile == null)
            return TypedResults.Problem(AgentProblemDetails.Invalid(
                $"Default model profile '{profileId}' was not found.", context));
        return profile.Format.IsImageGeneration()
            ? TypedResults.Problem(AgentProblemDetails.Invalid("图片生成连接不能用作默认聊天模型。", context))
            : null;
    }

    private static async Task<bool> IsDeniedAsync(
        IRoleAccessStore roles,
        HttpContext context,
        string tenantId,
        string agentId,
        CancellationToken cancellationToken) =>
        (await roles.FindDeniedAgentsAsync(
            tenantId, context.GetAgentRequest().User.PlatformIdentity, [agentId], cancellationToken).ConfigureAwait(false))
        .Count > 0;

    private static ProblemHttpResult AgentNotFound(HttpContext context, string agentId) =>
        TypedResults.Problem(AgentProblemDetails.NotFound($"Agent '{agentId}' was not found.", context));

    private static string RequireTenant(HttpContext context) =>
        AgentEndpointRequestMapper.RequireTenant(context);
}
