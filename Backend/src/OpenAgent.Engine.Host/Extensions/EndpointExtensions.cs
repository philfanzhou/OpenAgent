using OpenAgent.Contracts.Responses;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Host.Endpoints.Agents;
using OpenAgent.Engine.Host.Endpoints.Approvals;
using OpenAgent.Engine.Host.Endpoints.Chat;
using OpenAgent.Engine.Host.Endpoints.Conversations;
using OpenAgent.Engine.Host.Endpoints.Files;
using OpenAgent.Engine.Host.Endpoints.Provider;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Host.Security;
using Microsoft.AspNetCore.Mvc;

namespace OpenAgent.Engine.Host.Extensions;

internal static class EndpointExtensions
{
    public static IEndpointConventionBuilder MapAgentEndpoints(
        this IEndpointRouteBuilder endpoints,
        string pattern = "/api/v1/agent")
    {
        RouteGroupBuilder group = endpoints.MapGroup(pattern).RequireAuthorization();
        group.MapAgentChat();
        group.MapFileAssets();
        group.MapAgentCatalog();
        group.MapAgentProviderContract();
        group.MapConversations();
        group.MapApprovals();
        group.MapChatTasks();

        group.MapGet("/models", async (
            [FromServices] IModelCatalog catalog,
            [FromServices] IHostEnvironment environment,
            HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var models = await catalog.ListAsync(Endpoints.AgentEndpointRequestMapper.RequireTenant(context),
                context.GetAgentRequest().User, ct).ConfigureAwait(false);
            return TypedResults.Ok(new { models, managementEnabled = environment.IsDevelopment() });
        }).WithName("AvailableAgentModels").WithTags("Agent");

        group.MapGet("/runtimes", ([FromServices] IConfiguredRuntimeProfiles? profiles, HttpContext context) =>
        {
            string tenantId = Endpoints.AgentEndpointRequestMapper.RequireTenant(context);
            IReadOnlyList<RuntimeProfile> configured = profiles?.ListForTenant(tenantId) ?? [];
            return TypedResults.Ok(configured);
        }).WithName("AvailableAgentRuntimes").WithTags("Agent");

        group.MapGet("/me", async (
            HttpContext context,
            [FromServices] IRoleAccessStore roles,
            CancellationToken cancellationToken) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            IAgentUserContext user = context.GetAgentRequest().User;
            bool canManageAgentRoles = user is { IsAuthenticated: true, SsoIdentity: { } identity }
                && await roles.RegisterSsoUserAsync(Endpoints.AgentEndpointRequestMapper.RequireTenant(context),
                    identity, RoleAccessIdentity.DisplayName(context.User, identity),
                    RoleAccessIdentity.VerifiedEmail(context.User), cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(new MeResponse
            {
                CanManageAgentRoles = canManageAgentRoles,
                SsoIdentity = user.SsoIdentity,
                UserId = user.UserId,
                Username = user.Username,
                Email = user.Email,
                TenantId = user.TenantId,
                Roles = user.Roles,
                Groups = user.Groups,
                Claims = user.Claims,
                Audience = user.Audience,
                IsAuthenticated = user.IsAuthenticated
            });
        })
        .WithName("CurrentAgentUser")
        .WithTags("Agent");

        return group;
    }
}
