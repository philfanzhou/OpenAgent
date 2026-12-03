using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Host.Security;
using OpenAgent.Engine.Hosting.Errors;

namespace OpenAgent.Engine.Host.Endpoints.Admin.Roles;

internal static class RoleAccessEndpoints
{
    internal static void MapRoleAccessEndpoints(this IEndpointRouteBuilder endpoints)
    {
        RouteGroupBuilder group = endpoints.MapGroup("/api/v1/admin/role-access")
            .RequireAuthorization().WithTags("Agent Role Access")
            .AddEndpointFilter((invocation, next) =>
            {
                HttpContext context = invocation.HttpContext;
                context.Response.Headers.CacheControl = "no-store";
                return RoleAccessIdentity.CanManage(context.User)
                    ? next(invocation)
                    : ValueTask.FromResult<object?>(TypedResults.Problem(AgentProblemDetails.PermissionDenied(
                        "Agent role management requires the Admin role or agent.roles.manage scope.", context)));
            });

        group.MapGet("/configuration", GetConfigurationAsync);
        group.MapGet("/users", GetUsersAsync);
        group.MapPost("/roles", CreateRoleAsync);
        group.MapPut("/users/{userId:guid}", SetUserRoleAsync);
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
        [FromQuery] string? search, [FromQuery] int? skip, [FromServices] IRoleAccessStore store,
        HttpContext context, CancellationToken cancellationToken)
    {
        if (search?.Length > 256 || skip < 0)
        {
            return TypedResults.Problem(AgentProblemDetails.Invalid("Invalid user search or offset.", context));
        }
        return TypedResults.Ok(await store.ListUsersAsync(AgentEndpointRequestMapper.RequireTenant(context),
            search?.Trim(), skip ?? 0, 25, cancellationToken).ConfigureAwait(false));
    }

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
        _ => TypedResults.Problem(AgentProblemDetails.Conflict(
            "Role access changed concurrently. Refresh before saving again.", context))
    };

    private sealed record CreateRole(string? Name);
    private sealed record SetUserRole([property: JsonRequired] Guid? RoleId, long? Revision);
    private sealed record SavePolicy(bool? Restricted, Guid[]? RoleIds, long? Revision);
}
