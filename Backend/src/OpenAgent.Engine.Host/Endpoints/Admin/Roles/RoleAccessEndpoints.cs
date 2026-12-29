using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Hosting.Errors;
using OpenAgent.Engine.Host.Security;

namespace OpenAgent.Engine.Host.Endpoints.Admin.Roles;

internal static class RoleAccessEndpoints
{
    private const int PageSize = 25;
    private const string InvitationGone =
        "The pre-assignment no longer exists because it was removed or the user has signed in since.";
    private const string InvalidLogin = "Enter a login name or email address of up to 256 characters without spaces.";

    internal static void MapRoleAccessEndpoints(this IEndpointRouteBuilder endpoints)
    {
        RouteGroupBuilder group = endpoints.MapGroup("/api/v1/admin/role-access")
            .RequireAuthorization(PlatformAdminPolicy.Name).WithTags("Agent Role Access");

        group.MapGet("/configuration", GetConfigurationAsync);
        group.MapGet("/users", GetUsersAsync);
        group.MapGet("/users/match", MatchUsersAsync);
        group.MapGet("/users/summary", GetUserSummaryAsync);
        group.MapPost("/roles", CreateRoleAsync);
        group.MapPost("/invitations", CreateInvitationAsync);
        group.MapPut("/users/{userId:guid}", SetUserRoleAsync);
        group.MapDelete("/users/{userId:guid}", DeleteUserAsync);
        group.MapPut("/invitations/{invitationId:guid}", SetInvitationRoleAsync);
        group.MapDelete("/invitations/{invitationId:guid}", DeleteInvitationAsync);
        group.MapPut("/agents/{agentId}", SavePolicyAsync);
    }

    private static async Task<RoleAccessConfiguration> GetConfigurationAsync(
        [FromServices] IRoleAccessStore store, [FromServices] IAgentConfigProvider config,
        HttpContext context, CancellationToken cancellationToken)
    {
        string tenant = AgentEndpointRequestMapper.RequireTenant(context);
        return new RoleAccessConfiguration(
            await store.ListRolesAsync(tenant, cancellationToken).ConfigureAwait(false),
            await config.ListAgentsAsync(tenant, cancellationToken).ConfigureAwait(false),
            await store.ListPoliciesAsync(tenant, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<IResult> GetUsersAsync(
        [FromQuery] string? search, [FromQuery] Guid? roleId, [FromQuery] bool? unassigned, [FromQuery] int? skip,
        [FromServices] IRoleAccessStore store, HttpContext context, CancellationToken cancellationToken)
    {
        if (search?.Length > 256 || skip < 0 || (roleId is not null && unassigned == true))
        {
            return TypedResults.Problem(AgentProblemDetails.Invalid("Invalid user filter or offset.", context));
        }
        return TypedResults.Ok(await store.ListUsersAsync(AgentEndpointRequestMapper.RequireTenant(context),
            search?.Trim(), roleId, unassigned == true, skip ?? 0, PageSize, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<IResult> GetUserSummaryAsync(
        [FromServices] IRoleAccessStore store, HttpContext context, CancellationToken cancellationToken) =>
        TypedResults.Ok(await store.SummarizeUsersAsync(
            AgentEndpointRequestMapper.RequireTenant(context), cancellationToken).ConfigureAwait(false));

    private static async Task<IResult> CreateRoleAsync(
        CreateRole request, [FromServices] IRoleAccessStore store, HttpContext context, CancellationToken cancellationToken)
    {
        string? name = request.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80 || name.Any(char.IsControl))
        {
            return TypedResults.Problem(AgentProblemDetails.Invalid("Enter a role name up to 80 characters.", context));
        }
        AccessRole? role = await store.CreateRoleAsync(AgentEndpointRequestMapper.RequireTenant(context),
            name, cancellationToken).ConfigureAwait(false);
        return role is null
            ? TypedResults.Problem(AgentProblemDetails.Conflict("A role with that name already exists.", context))
            : TypedResults.Created((string?)null, role);
    }

    private static async Task<IResult> SetUserRoleAsync(
        Guid userId, SetUserRole request, [FromServices] IRoleAccessStore store,
        HttpContext context, CancellationToken cancellationToken)
    {
        if (request.Revision is not >= 0)
        {
            return TypedResults.Problem(AgentProblemDetails.Invalid("A valid revision is required.", context));
        }
        RoleAccessWriteResult result = await store.SetUserRoleAsync(AgentEndpointRequestMapper.RequireTenant(context),
            userId, request.RoleId, request.Revision.Value, cancellationToken).ConfigureAwait(false);
        return WriteResult(result, context);
    }

    private static async Task<IResult> DeleteUserAsync(
        Guid userId, [FromQuery] long? revision, [FromServices] IRoleAccessStore store,
        HttpContext context, CancellationToken cancellationToken)
    {
        if (revision is not >= 0)
        {
            return TypedResults.Problem(AgentProblemDetails.Invalid("A valid revision is required.", context));
        }
        RoleAccessWriteResult result = await store.DeleteUserAsync(AgentEndpointRequestMapper.RequireTenant(context),
            userId, revision.Value, cancellationToken).ConfigureAwait(false);
        return WriteResult(result, context);
    }

    private static bool ValidLogin([NotNullWhen(true)] string? login) =>
        login is { Length: > 0 and <= 256 } && !login.Any(char.IsWhiteSpace) && !login.Any(char.IsControl);

    private static async Task<IResult> MatchUsersAsync(
        [FromQuery] string? login, [FromServices] IRoleAccessStore store,
        HttpContext context, CancellationToken cancellationToken)
    {
        login = login?.Trim();
        if (!ValidLogin(login)) return TypedResults.Problem(AgentProblemDetails.Invalid(InvalidLogin, context));
        return TypedResults.Ok(await store.MatchUsersAsync(AgentEndpointRequestMapper.RequireTenant(context),
            login, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<IResult> CreateInvitationAsync(
        CreateInvitation request, [FromServices] IRoleAccessStore store,
        HttpContext context, CancellationToken cancellationToken)
    {
        string? login = request.Login?.Trim();
        if (!ValidLogin(login)) return TypedResults.Problem(AgentProblemDetails.Invalid(InvalidLogin, context));
        if (request.RoleId is not { } roleId)
        {
            return TypedResults.Problem(AgentProblemDetails.Invalid("Select the role to assign at first sign-in.", context));
        }
        string tenant = AgentEndpointRequestMapper.RequireTenant(context);
        RoleAccessWriteResult created = await store.CreateInvitationAsync(tenant, login, roleId, cancellationToken)
            .ConfigureAwait(false);
        return created switch
        {
            RoleAccessWriteResult.Saved => TypedResults.Created(),
            RoleAccessWriteResult.InvalidRole => TypedResults.Problem(AgentProblemDetails.Invalid(
                "Select a role belonging to this tenant.", context)),
            _ => TypedResults.Problem(AgentProblemDetails.Conflict(
                "This login is already in the user list. Change its role there instead.", context))
        };
    }

    private static async Task<IResult> SetInvitationRoleAsync(
        Guid invitationId, SetInvitationRole request, [FromServices] IRoleAccessStore store,
        HttpContext context, CancellationToken cancellationToken)
    {
        if (request.RoleId is not { } roleId)
        {
            return TypedResults.Problem(AgentProblemDetails.Invalid("Select a role to keep for this pre-assignment.", context));
        }
        RoleAccessWriteResult result = await store.SetInvitationRoleAsync(
            AgentEndpointRequestMapper.RequireTenant(context), invitationId, roleId, cancellationToken)
            .ConfigureAwait(false);
        return result switch
        {
            RoleAccessWriteResult.Saved => TypedResults.NoContent(),
            RoleAccessWriteResult.NotFound => TypedResults.Problem(AgentProblemDetails.NotFound(InvitationGone, context)),
            _ => TypedResults.Problem(AgentProblemDetails.Invalid("Select a role belonging to this tenant.", context))
        };
    }

    private static async Task<IResult> DeleteInvitationAsync(
        Guid invitationId, [FromServices] IRoleAccessStore store, HttpContext context, CancellationToken cancellationToken)
    {
        bool deleted = await store.DeleteInvitationAsync(
            AgentEndpointRequestMapper.RequireTenant(context), invitationId, cancellationToken).ConfigureAwait(false);
        return deleted
            ? TypedResults.NoContent()
            : TypedResults.Problem(AgentProblemDetails.NotFound(InvitationGone, context));
    }

    private static async Task<IResult> SavePolicyAsync(
        string agentId, SavePolicy request, [FromServices] IRoleAccessStore store,
        HttpContext context, CancellationToken cancellationToken)
    {
        if (agentId.Length > 256 || request.Revision is not >= 0 || request.Restricted is null || request.RoleIds is null
            || (!request.Restricted.Value && request.RoleIds.Length > 0))
        {
            return TypedResults.Problem(AgentProblemDetails.Invalid("Invalid Agent role policy.", context));
        }
        RoleAccessWriteResult result = await store.SavePolicyAsync(AgentEndpointRequestMapper.RequireTenant(context),
            new AgentRolePolicy(agentId, request.Restricted.Value, request.RoleIds, request.Revision.Value),
            cancellationToken).ConfigureAwait(false);
        return WriteResult(result, context);
    }

    private static IResult WriteResult(RoleAccessWriteResult result, HttpContext context) => result switch
    {
        RoleAccessWriteResult.Saved => TypedResults.NoContent(),
        RoleAccessWriteResult.NotFound => TypedResults.Problem(AgentProblemDetails.NotFound(
            "The user or Agent was not found in this tenant.", context)),
        RoleAccessWriteResult.InvalidRole => TypedResults.Problem(AgentProblemDetails.Invalid(
            "Select a role belonging to this tenant.", context)),
        RoleAccessWriteResult.LastAdministrator => TypedResults.Problem(statusCode: StatusCodes.Status409Conflict,
            title: "LastAdministrator", detail: "每个租户至少保留一名管理员，请先为其他用户分配 Admin。"),
        _ => TypedResults.Problem(AgentProblemDetails.Conflict(
            "Role access changed concurrently. Refresh before saving again.", context))
    };

    private sealed record CreateRole(string? Name);
    private sealed record SetUserRole([property: JsonRequired] Guid? RoleId, long? Revision);
    private sealed record CreateInvitation(string? Login, Guid? RoleId);
    private sealed record SetInvitationRole([property: JsonRequired] Guid? RoleId);
    private sealed record SavePolicy(bool? Restricted, Guid[]? RoleIds, long? Revision);
}
