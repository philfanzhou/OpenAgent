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
    internal sealed record StatusRequest(SkillPublishStatus? Status, string? CurrentVersion);
    internal sealed record BindingRequest(string[]? AgentIds, string? CurrentVersion);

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

        group.MapPut("/skills/{skillId}/status", SetSkillStatusAsync)
            .WithName("SetSkillStatus")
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
        AccessScope scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
        if (!AgentAccess.TrySelectAgent(context, scope, out var candidates))
            return TypedResults.Problem(AgentProblemDetails.NotFound("指定的 Agent 不存在或不可用。", context));
        return TypedResults.Ok(await ownership.ListSkillsAsync(RequireTenant(context), candidates, cancellationToken)
            .ConfigureAwait(false));
    }

    private static async Task<Results<Ok<SkillInstanceConfig>, ProblemHttpResult>> SetSkillAgentsAsync(
        string skillId,
        [FromBody] BindingRequest request,
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            AccessScope scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
            SkillInstanceConfig? skill = await ownership.SetSkillAgentsAsync(
                RequireTenant(context), skillId, request.AgentIds, scope, cancellationToken, request.CurrentVersion).ConfigureAwait(false);
            return skill == null ? SkillNotFound(context, skillId) : TypedResults.Ok(skill);
        }
        catch (ResourceOwnershipException exception)
        {
            return OwnershipProblem(exception, context);
        }
    }

    private static async Task<Results<Ok<SkillInstanceConfig>, ProblemHttpResult>> SetSkillStatusAsync(
        string skillId,
        [FromBody] StatusRequest request,
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (request.Status is not { } status || !Enum.IsDefined(status)) return InvalidStatus(context);
        if (string.IsNullOrWhiteSpace(request.CurrentVersion))
            return TypedResults.Problem(AgentProblemDetails.Invalid("请提供当前 Skill 版本。", context));
        try
        {
            var scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
            var skill = await ownership.SetSkillStatusAsync(RequireTenant(context), skillId, status,
                request.CurrentVersion, scope, cancellationToken).ConfigureAwait(false);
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
        var skill = await FindVisibleSkillAsync(ownership, roles, context, skillId, cancellationToken).ConfigureAwait(false);
        if (skill == null) return SkillNotFound(context, skillId);
        string? markdown = await packages.ReadMarkdownAsync(RequireTenant(context), skill, cancellationToken).ConfigureAwait(false);
        return markdown == null ? SkillNotFound(context, skillId) : TypedResults.Ok(new SkillMarkdownResponse
        {
            Markdown = markdown,
            Status = skill.Status,
            CurrentVersion = skill.CurrentVersion,
            AgentIds = skill.AgentIds ?? [],
            CanEditDefinition = skill.CanEditDefinition == true
        });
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
        AccessScope scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
        try
        {
            if (request.Status is { } status && !Enum.IsDefined(status)) return InvalidStatus(context);
            var previous = await ownership.RequireRemovableSkillAsync(
                RequireTenant(context), skillId, scope, cancellationToken).ConfigureAwait(false);
            if (previous == null) return SkillNotFound(context, skillId);
            SkillCatalogStore.CheckVersion(previous, request.CurrentVersion);
            SkillInstanceConfig? skill = await packages.UpdateMarkdownAsync(
                RequireTenant(context),
                context.GetAgentRequest().User.UserId,
                skillId,
                request.Markdown,
                cancellationToken,
                request.AgentIds == null ? null : OwnershipRules.Merge(request.AgentIds, null, scope),
                request.Status,
                SkillRevision.From(previous)).ConfigureAwait(false);
            return skill == null ? SkillNotFound(context, skillId)
                : TypedResults.Ok(skill.ForViewer(skill.AgentIds ?? previous.AgentIds ?? [], scope.Accessible));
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
        if (!context.Request.HasFormContentType)
            return TypedResults.Problem(AgentProblemDetails.Invalid(
                "A multipart .zip or .md Skill file is required.", context));

        IFormCollection form = await context.Request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
        if (!TryReadStatus(form, out var status)) return InvalidStatus(context);
        if (!TryReadCreateOnly(form, out bool createOnly))
            return TypedResults.Problem(AgentProblemDetails.Invalid("createOnly must be true or false.", context));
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
                    form.ContainsKey("agentIds") ? form["agentIds"].Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!).ToArray() : null,
                    status, form["currentVersion"].FirstOrDefault(), createOnly)).ConfigureAwait(false);
            var skill = result.Skill.ForViewer(result.Skill.AgentIds ?? [], scope.Accessible);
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
        [FromQuery] string? currentVersion,
        [FromQuery] string? sha256,
        HttpContext context,
        string skillId,
        CancellationToken cancellationToken)
    {
        string tenantId = RequireTenant(context);
        try
        {
            AccessScope scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
            var previous = await ownership.RequireRemovableSkillAsync(tenantId, skillId, scope, cancellationToken).ConfigureAwait(false);
            if (previous == null) return SkillNotFound(context, skillId);
            SkillCatalogStore.CheckVersion(previous, currentVersion);
            // 同名重建会从版本 1 开始，包索引摘要还包含每次上传生成的文件对象键。
            if (sha256 != null && !string.Equals(previous.Sha256 ?? string.Empty, sha256, StringComparison.OrdinalIgnoreCase))
                throw SkillCatalogStore.Conflict();
            return await packages.DeleteCatalogAsync(
                tenantId, skillId, SkillRevision.From(previous), cancellationToken).ConfigureAwait(false)
                ? TypedResults.NoContent()
                : SkillNotFound(context, skillId);
        }
        catch (ResourceOwnershipException exception)
        {
            return OwnershipProblem(exception, context);
        }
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
        if (!context.Request.HasFormContentType)
            return TypedResults.Problem(AgentProblemDetails.Invalid(
                "A multipart .zip or .md Skill file is required.", context));

        IFormCollection form = await context.Request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
        if (!TryReadStatus(form, out var status)) return InvalidStatus(context);
        if (!TryReadCreateOnly(form, out bool createOnly))
            return TypedResults.Problem(AgentProblemDetails.Invalid("createOnly must be true or false.", context));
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
                new SkillUploadScope(scope.Accessible, agentId, Status: status,
                    CurrentVersion: form["currentVersion"].FirstOrDefault(), CreateOnly: createOnly)).ConfigureAwait(false);
            var skill = result.Skill.ForViewer(result.Skill.AgentIds ?? [], scope.Accessible);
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
                if (skill.AgentIds == null || !skill.AgentIds.Contains(agentId)) return SkillNotFound(context, skillId);
                List<string> remaining = skill.AgentIds.Where(id => id != agentId).ToList();
                if (remaining.Count == 0)
                {
                    // The response only includes visible owners. Preserve the permission error for hidden bindings.
                    await ownership.RequireRemovableSkillAsync(tenantId, skill.Id, scope, cancellationToken).ConfigureAwait(false);
                    return TypedResults.Problem(AgentProblemDetails.Conflict(
                        "删除最后一个归属会将 Skill 设为通用。请在归属设置中明确调整可用范围。", context));
                }
                SkillInstanceConfig? updated = await ownership.SetSkillAgentsAsync(
                    tenantId, skillId, remaining, scope, cancellationToken,
                    skill.CurrentVersion).ConfigureAwait(false);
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
            SkillPackageDeleteResult.TenantMismatch => AgentAccess.Forbidden(context),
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

    private static bool TryReadCreateOnly(IFormCollection form, out bool createOnly)
    {
        createOnly = false;
        return !form.TryGetValue("createOnly", out var values)
            || (values.Count == 1 && bool.TryParse(values[0], out createOnly));
    }

    private static bool TryReadStatus(IFormCollection form, out SkillPublishStatus? status)
    {
        status = null;
        if (!form.TryGetValue("status", out var values)) return true;
        if (values.Count != 1 || !int.TryParse(values[0], out int value) || !Enum.IsDefined((SkillPublishStatus)value))
            return false;
        status = (SkillPublishStatus)value;
        return true;
    }

    private static ProblemHttpResult InvalidStatus(HttpContext context) =>
        TypedResults.Problem(AgentProblemDetails.Invalid("Skill 发布状态只能是草稿、待审核或已发布。", context));

    private static ProblemHttpResult OwnershipProblem(ResourceOwnershipException exception, HttpContext context) =>
        TypedResults.Problem(exception switch
        {
            { Conflict: true } => AgentProblemDetails.Conflict(exception.Message, context),
            { Forbidden: true } => AgentProblemDetails.PermissionDenied(exception.Message, context),
            _ => AgentProblemDetails.Invalid(exception.Message, context)
        });

    private static ProblemHttpResult SkillNotFound(HttpContext context, string skillId) =>
        TypedResults.Problem(AgentProblemDetails.NotFound($"Skill '{skillId}' was not found.", context));

    private static string RequireTenant(HttpContext context) =>
        AgentEndpointRequestMapper.RequireTenant(context);
}
