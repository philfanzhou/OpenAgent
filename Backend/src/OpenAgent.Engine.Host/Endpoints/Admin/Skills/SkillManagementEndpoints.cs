using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;
using OpenAgent.Contracts.Skills;
using OpenAgent.Contracts.Responses;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Config;
using OpenAgent.Engine.Host.Endpoints;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Hosting.Errors;

namespace OpenAgent.Engine.Host.Endpoints.Admin.Skills;

internal static class SkillManagementEndpoints
{
    private const string AgentConfigReadScope = "agent.config.read";
    private const string AgentConfigWriteScope = "agent.config.write";
    private const string SkillConfigWriteScope = "skill.config.write";
    private const string GenericMediaType = "application/octet-stream";
    private const string AdminSkillsTag = "Admin Skills";

    public static IEndpointConventionBuilder MapManagementEndpoints(
        this IEndpointRouteBuilder endpoints,
        string pattern = "/api/v1/admin")
    {
        RouteGroupBuilder group = endpoints.MapGroup(pattern).RequireAuthorization();

        group.MapGet("/skills", ListSkillsAsync)
            .WithName("ListSkills")
            .WithTags(AdminSkillsTag);

        group.MapPut("/skills/{skillId}/agents", SetSkillAgentsAsync)
            .WithName("SetSkillAgents")
            .WithTags(AdminSkillsTag);

        group.MapGet("/skills/{skillId}/source", ReadSkillSourceAsync)
            .WithName("ReadSkillSource")
            .WithTags(AdminSkillsTag);

        group.MapPut("/skills/{skillId}/source", UpdateSkillSourceAsync)
            .WithName("UpdateSkillSource")
            .WithTags(AdminSkillsTag);

        group.MapGet("/skills/{skillId}", GetSkillAsync)
            .WithName("GetSkill")
            .WithTags(AdminSkillsTag);

        group.MapPost("/skills/packages", UploadSkillPackageAsync)
            .DisableAntiforgery()
            .WithName("UploadSkillPackage")
            .WithTags(AdminSkillsTag);

        group.MapDelete("/skills/{skillId}", DeleteSkillAsync)
            .WithName("DeleteSkill")
            .WithTags(AdminSkillsTag);

        group.MapPost("/skills/{agentId}/packages", InstallSkillPackageAsync)
            .DisableAntiforgery()
            .WithName("InstallSkillPackage")
            .WithTags(AdminSkillsTag);

        group.MapDelete("/skills/{agentId}/{skillId}", DeleteAgentSkillAsync)
            .WithName("DeleteAgentSkill")
            .WithTags(AdminSkillsTag);

        return group;
    }

    // 归属 Agent 全部无权限的 Skill 不出现在列表里；响应里的 agentIds 只含当前用户可见的 Agent。
    private static async Task<Results<Ok<IReadOnlyList<SkillInstanceConfig>>, ProblemHttpResult>> ListSkillsAsync(
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!HasScope(context, AgentConfigReadScope))
            return Forbidden(context, AgentConfigReadScope);
        AccessScope scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(await ownership.ListSkillsAsync(RequireTenant(context), scope, cancellationToken)
            .ConfigureAwait(false));
    }

    private static async Task<Results<Ok<SkillInstanceConfig>, ProblemHttpResult>> SetSkillAgentsAsync(
        string skillId,
        [FromBody] AgentOwnershipRequest request,
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!HasScope(context, SkillConfigWriteScope))
            return Forbidden(context, SkillConfigWriteScope);
        try
        {
            AccessScope scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
            SkillInstanceConfig? skill = await ownership.SetSkillAgentsAsync(
                RequireTenant(context), skillId, request.AgentIds, scope, cancellationToken).ConfigureAwait(false);
            return skill == null ? SkillNotFound(context, skillId) : TypedResults.Ok(skill);
        }
        catch (ResourceOwnershipException exception)
        {
            return OwnershipProblem(exception, context);
        }
    }

    private static async Task<Results<Ok<SkillMarkdownResponse>, ProblemHttpResult>> ReadSkillSourceAsync(
        [FromServices] ISkillPackageManagementService packages,
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        string skillId,
        CancellationToken cancellationToken)
    {
        if (!HasScope(context, AgentConfigReadScope))
            return Forbidden(context, AgentConfigReadScope);
        if (await FindVisibleSkillAsync(ownership, roles, context, skillId, cancellationToken).ConfigureAwait(false) == null)
            return SkillNotFound(context, skillId);
        string? markdown = await packages.ReadMarkdownAsync(
            RequireTenant(context),
            skillId,
            cancellationToken).ConfigureAwait(false);
        return markdown == null
            ? SkillNotFound(context, skillId)
            : TypedResults.Ok(new SkillMarkdownResponse { Markdown = markdown });
    }

    private static async Task<Results<Ok<SkillInstanceConfig>, ProblemHttpResult>> UpdateSkillSourceAsync(
        [FromServices] ISkillPackageManagementService packages,
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        [FromBody] SkillMarkdownUpdateRequest request,
        HttpContext context,
        string skillId,
        CancellationToken cancellationToken)
    {
        if (!HasScope(context, AgentConfigWriteScope))
            return Forbidden(context, AgentConfigWriteScope);
        AccessScope scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
        try
        {
            if (await ownership.RequireRemovableSkillAsync(RequireTenant(context), skillId, scope, cancellationToken).ConfigureAwait(false) == null)
                return SkillNotFound(context, skillId);
            SkillInstanceConfig? skill = await packages.UpdateMarkdownAsync(
                RequireTenant(context),
                context.GetAgentRequest().User.UserId,
                skillId,
                request.Markdown,
                cancellationToken,
                request.AgentIds == null ? null : OwnershipRules.Merge(request.AgentIds, null, scope)).ConfigureAwait(false);
            if (skill == null)
                return SkillNotFound(context, skillId);
            var saved = await ownership.GetSkillAsync(RequireTenant(context), skillId, scope, cancellationToken).ConfigureAwait(false);
            return saved == null ? SkillNotFound(context, skillId) : TypedResults.Ok(saved);
        }
        catch (ResourceOwnershipException exception)
        {
            return OwnershipProblem(exception, context);
        }
        catch (InvalidOperationException exception)
        {
            return TypedResults.Problem(AgentProblemDetails.Invalid(exception.Message, context));
        }
    }

    private static async Task<Results<Ok<SkillInstanceConfig>, ProblemHttpResult>> GetSkillAsync(
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        string skillId,
        CancellationToken cancellationToken)
    {
        if (!HasScope(context, AgentConfigReadScope))
            return Forbidden(context, AgentConfigReadScope);
        SkillInstanceConfig? skill = await FindVisibleSkillAsync(ownership, roles, context, skillId, cancellationToken)
            .ConfigureAwait(false);
        return skill == null ? SkillNotFound(context, skillId) : TypedResults.Ok(skill);
    }

    // 表单可带 agentId：上传的 Skill 归属该 Agent；不带时新 Skill 视为通用，重新上传沿用原有归属。
    private static async Task<Results<Ok<SkillUploadResponse>, ProblemHttpResult>> UploadSkillPackageAsync(
        [FromServices] ISkillPackageManagementService packages,
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!HasScope(context, AgentConfigWriteScope))
            return Forbidden(context, AgentConfigWriteScope);
        if (!context.Request.HasFormContentType)
            return TypedResults.Problem(AgentProblemDetails.Invalid(
                "A multipart .zip or .md Skill file is required.", context));

        IFormCollection form = await context.Request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
        IFormFile? file = form.Files.GetFile("file");
        if (file == null)
            return TypedResults.Problem(AgentProblemDetails.Invalid(
                "The multipart field 'file' is required.", context));
        if (file.Length > ISkillPackageManagementService.MaxPackageBytes)
            return TypedResults.Problem(AgentProblemDetails.Invalid(
                "Skill package exceeds the 4 MB limit.", context));

        AccessScope scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
        string tenantId = RequireTenant(context);
        string? agentId = form["agentId"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(agentId) && !scope.Accessible.Contains(agentId))
            return TypedResults.Problem(AgentProblemDetails.Invalid(
                $"Agent '{agentId}' was not found or is not available.", context));

        try
        {
            await using Stream stream = file.OpenReadStream();
            SkillPackageUploadResult result = await packages.UploadAsync(
                tenantId,
                context.GetAgentRequest().User.UserId,
                Path.GetFileName(file.FileName),
                string.IsNullOrWhiteSpace(file.ContentType) ? GenericMediaType : file.ContentType,
                stream,
                cancellationToken,
                new SkillUploadScope(scope.Accessible, agentId,
                    form.ContainsKey("agentIds") ? form["agentIds"].Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!).ToArray() : null)).ConfigureAwait(false);
            SkillInstanceConfig skill = result.Skill;
            return TypedResults.Ok(new SkillUploadResponse
            {
                Skill = skill,
                Storage = "object-storage-directory"
            });
        }
        catch (ResourceOwnershipException exception)
        {
            return OwnershipProblem(exception, context);
        }
        catch (InvalidOperationException exception)
        {
            return TypedResults.Problem(AgentProblemDetails.Invalid(exception.Message, context));
        }
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteSkillAsync(
        [FromServices] ISkillPackageManagementService packages,
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        string skillId,
        CancellationToken cancellationToken)
    {
        if (!HasScope(context, SkillConfigWriteScope))
            return Forbidden(context, SkillConfigWriteScope);
        string tenantId = RequireTenant(context);
        try
        {
            AccessScope scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
            if (await ownership.RequireRemovableSkillAsync(tenantId, skillId, scope, cancellationToken).ConfigureAwait(false) == null)
                return SkillNotFound(context, skillId);
        }
        catch (ResourceOwnershipException exception)
        {
            return OwnershipProblem(exception, context);
        }
        return await packages.DeleteCatalogAsync(
            tenantId,
            skillId,
            cancellationToken).ConfigureAwait(false)
            ? TypedResults.NoContent()
            : SkillNotFound(context, skillId);
    }

    // 为指定 Agent 安装：Skill 进入租户目录并归属该 Agent，不再写进 Agent 配置的内嵌实例。
    private static async Task<Results<Ok<SkillInstallResponse>, ProblemHttpResult>> InstallSkillPackageAsync(
        [FromServices] ISkillPackageManagementService packages,
        [FromServices] ConfigurationService configuration,
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        string agentId,
        CancellationToken cancellationToken)
    {
        if (!HasScope(context, SkillConfigWriteScope))
            return Forbidden(context, SkillConfigWriteScope);
        if (!context.Request.HasFormContentType)
            return TypedResults.Problem(AgentProblemDetails.Invalid(
                "A multipart .zip or .md Skill file is required.", context));

        IFormCollection form = await context.Request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
        IFormFile? file = form.Files.GetFile("file");
        if (file == null)
            return TypedResults.Problem(AgentProblemDetails.Invalid(
                "The multipart field 'file' is required.", context));
        string extension = Path.GetExtension(file.FileName);
        if (!string.Equals(extension, ".zip", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(extension, ".md", StringComparison.OrdinalIgnoreCase))
        {
            return TypedResults.Problem(AgentProblemDetails.Invalid(
                "Skill upload must be a .zip package or a single .md file.", context));
        }
        if (file.Length > ISkillPackageManagementService.MaxPackageBytes)
            return TypedResults.Problem(AgentProblemDetails.Invalid(
                "Skill package exceeds the 4 MB limit.", context));

        AccessScope scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
        string tenantId = RequireTenant(context);
        if (!scope.Accessible.Contains(agentId))
            return TypedResults.Problem(AgentProblemDetails.NotFound($"Agent '{agentId}' was not found.", context));

        try
        {
            await using Stream stream = file.OpenReadStream();
            SkillPackageUploadResult result = await packages.UploadAsync(
                tenantId,
                context.GetAgentRequest().User.UserId,
                Path.GetFileName(file.FileName),
                string.IsNullOrWhiteSpace(file.ContentType) ? GenericMediaType : file.ContentType,
                stream,
                cancellationToken,
                new SkillUploadScope(scope.Accessible, agentId)).ConfigureAwait(false);
            SkillInstanceConfig skill = result.Skill;
            AgentConfigEntity? agent = await configuration.GetAgentAsync(agentId, tenantId, cancellationToken)
                .ConfigureAwait(false);
            return TypedResults.Ok(new SkillInstallResponse
            {
                Skill = skill,
                CurrentVersion = agent?.CurrentVersion ?? string.Empty,
                Storage = "object-storage"
            });
        }
        catch (ResourceOwnershipException exception)
        {
            return OwnershipProblem(exception, context);
        }
        catch (InvalidOperationException exception)
        {
            return TypedResults.Problem(AgentProblemDetails.Invalid(exception.Message, context));
        }
    }

    // 解除 Agent 对目录 Skill 的归属（最后一个归属时变为未归类）；存量内嵌实例仍走原有删除路径。
    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteAgentSkillAsync(
        [FromServices] ISkillPackageManagementService packages,
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        string agentId,
        string skillId,
        CancellationToken cancellationToken)
    {
        if (!HasScope(context, SkillConfigWriteScope))
            return Forbidden(context, SkillConfigWriteScope);
        string tenantId = RequireTenant(context);
        try
        {
            AccessScope scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
            if (!scope.Accessible.Contains(agentId))
                return TypedResults.Problem(AgentProblemDetails.NotFound($"Agent '{agentId}' was not found.", context));
            SkillInstanceConfig? skill = await ownership.GetSkillAsync(tenantId, skillId, scope, cancellationToken)
                .ConfigureAwait(false);
            if (skill != null)
            {
                List<string> remaining = skill.AgentIds?.Where(id => id != agentId).ToList() ?? [];
                SkillInstanceConfig? updated = await ownership.SetSkillAgentsAsync(
                    tenantId, skillId, remaining.Count == 0 ? null : remaining, scope, cancellationToken).ConfigureAwait(false);
                return updated == null
                    ? SkillNotFound(context, skillId)
                    : TypedResults.NoContent();
            }
        }
        catch (ResourceOwnershipException exception)
        {
            return OwnershipProblem(exception, context);
        }

        SkillPackageDeleteResult result = await packages.DeleteAsync(
            agentId,
            tenantId,
            skillId,
            context.Request.Headers.IfMatch.FirstOrDefault(),
            cancellationToken).ConfigureAwait(false);
        return result switch
        {
            SkillPackageDeleteResult.Deleted => TypedResults.NoContent(),
            SkillPackageDeleteResult.Conflict => TypedResults.Problem(AgentProblemDetails.Conflict(
                "The agent configuration changed concurrently. Retry with a fresh If-Match version.", context)),
            SkillPackageDeleteResult.TenantMismatch => Forbidden(context, SkillConfigWriteScope),
            _ => TypedResults.Problem(AgentProblemDetails.NotFound(
                $"Skill '{skillId}' was not found on agent '{agentId}'.", context))
        };
    }

    private static async Task<SkillInstanceConfig?> FindVisibleSkillAsync(
        ResourceOwnership ownership,
        IRoleAccessStore roles,
        HttpContext context,
        string skillId,
        CancellationToken cancellationToken)
    {
        AccessScope scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
        return await ownership.GetSkillAsync(RequireTenant(context), skillId, scope, cancellationToken).ConfigureAwait(false);
    }

    private static ProblemHttpResult OwnershipProblem(ResourceOwnershipException exception, HttpContext context) =>
        exception.Forbidden
            ? TypedResults.Problem(AgentProblemDetails.PermissionDenied(exception.Message, context))
            : TypedResults.Problem(AgentProblemDetails.Invalid(exception.Message, context));

    private static ProblemHttpResult SkillNotFound(HttpContext context, string skillId) =>
        TypedResults.Problem(AgentProblemDetails.NotFound($"Skill '{skillId}' was not found.", context));

    private static ProblemHttpResult Forbidden(HttpContext context, string requiredScope) =>
        TypedResults.Problem(AgentProblemDetails.PermissionDenied(
            $"Access denied due to insufficient permissions. Missing required scope: {requiredScope}.", context));

    private static bool HasScope(HttpContext context, string requiredScope)
    {
        return context.User.Identity?.IsAuthenticated == true;
    }

    private static string RequireTenant(HttpContext context) =>
        AgentEndpointRequestMapper.RequireTenant(context);
}
