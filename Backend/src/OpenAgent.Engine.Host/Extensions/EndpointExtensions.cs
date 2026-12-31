using OpenAgent.Contracts.Responses;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Conversation;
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
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace OpenAgent.Engine.Host.Extensions;

internal static class EndpointExtensions
{
    private const string AgentTag = "Agent";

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

        // Workspace users need diagnostic status, never cross-tenant counts or exceptions.
        group.MapGet("/health-report", async (
            [FromServices] HealthCheckService service, HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            HealthReport report = await service.CheckHealthAsync(registration => registration.Name is
                "redis" or "database" or "file-object-storage" or "agent-config" or "model-config", ct)
                .ConfigureAwait(false);
            return TypedResults.Ok(new HealthReportResponse
            {
                Service = "Engine",
                Status = report.Status.ToString(),
                TotalDurationMs = Math.Round(report.TotalDuration.TotalMilliseconds),
                Items = report.Entries.Select(entry => new HealthReportItemResponse
                {
                    Key = entry.Key,
                    Status = entry.Value.Status.ToString(),
                    LatencyMs = Math.Round(entry.Value.Duration.TotalMilliseconds)
                }).ToArray()
            });
        }).WithName("AgentHealthReport").WithTags(AgentTag);

        group.MapGet("/models", async (
            [FromServices] IModelCatalog catalog,
            HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var models = await catalog.ListAsync(Endpoints.AgentEndpointRequestMapper.RequireTenant(context),
                context.GetAgentRequest().User, ct).ConfigureAwait(false);
            return TypedResults.Ok(new { models });
        }).WithName("AvailableAgentModels").WithTags(AgentTag);

        group.MapGet("/runtimes", ([FromServices] IConfiguredRuntimeProfiles? profiles, HttpContext context) =>
        {
            string tenantId = Endpoints.AgentEndpointRequestMapper.RequireTenant(context);
            IReadOnlyList<RuntimeProfile> configured = profiles?.ListForTenant(tenantId) ?? [];
            return TypedResults.Ok(configured);
        }).WithName("AvailableAgentRuntimes").WithTags(AgentTag);

        // Router ACL evaluation must not register users or initialize the tenant administrator.
        group.MapGet("/current-roles", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var user = context.GetAgentRequest().User;
            if (context.Features.Get<ChannelUser>() is { } employee)
                return Results.Ok(employee);
            return Results.Ok(new { user.TenantId, user.UserId, user.Roles });
        }).WithName("CurrentPlatformRoles").WithTags(AgentTag);

        static async Task<IResult> AccountMemoryAsync(HttpContext context, [FromServices] IAccountMemory memory, CancellationToken ct)
        {
            context.Response.Headers.CacheControl = "no-store";
            var user = context.GetAgentRequest().User;
            if (!user.IsAuthenticated || string.IsNullOrWhiteSpace(user.UserId)) return TypedResults.Unauthorized();
            string tenant = Endpoints.AgentEndpointRequestMapper.RequireTenant(context);
            if (HttpMethods.IsGet(context.Request.Method))
                return TypedResults.Ok(new { note = await memory.ReadAsync(tenant, user.UserId, ct) });
            string? note = null;
            if (HttpMethods.IsPut(context.Request.Method))
            {
                if (!context.Request.HasJsonContentType() || context.Request.ContentLength is not (> 0 and <= 16384))
                    return TypedResults.BadRequest();
                try { note = await System.Text.Json.JsonSerializer.DeserializeAsync<string>(context.Request.Body, cancellationToken: ct); }
                catch (System.Text.Json.JsonException) { return TypedResults.BadRequest(); }
                if (string.IsNullOrWhiteSpace(note) || note.Length > 2000 || note.Contains('\0')) return TypedResults.BadRequest();
            }
            await memory.WriteAsync(tenant, user.UserId, note, ct);
            return TypedResults.NoContent();
        }

        group.MapGet("/me/memory", AccountMemoryAsync).WithName("GetAccountMemory").WithTags(AgentTag);
        group.MapPut("/me/memory", AccountMemoryAsync).WithName("PutAccountMemory").WithTags(AgentTag);
        group.MapDelete("/me/memory", AccountMemoryAsync).WithName("DeleteAccountMemory").WithTags(AgentTag);

        group.MapGet("/me", async (
            HttpContext context,
            [FromServices] IRoleAccessStore roles,
            CancellationToken cancellationToken) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            IAgentUserContext user = context.GetAgentRequest().User;
            SsoIdentity? identity = user.IsAuthenticated ? user.PlatformIdentity : null;
            string tenant = Endpoints.AgentEndpointRequestMapper.RequireTenant(context);
            AccessRole? assigned = identity == null ? null : await roles.RegisterUserAsync(
                tenant, identity, RoleAccessIdentity.LoginName(context.User, identity),
                RoleAccessIdentity.VerifiedEmail(context.User), user.Username, cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(new MeResponse
            {
                CanManageSettings = assigned?.IsAdministrator == true,
                InitialAdministrator = identity == null ? null
                    : await roles.GetInitialAdministratorAsync(tenant,
                        cancellationToken).ConfigureAwait(false),
                CanManageAgentRoles = assigned?.IsAdministrator == true,
                SsoIdentity = user.SsoIdentity,
                UserId = user.UserId,
                Username = user.Username,
                Email = user.Email,
                TenantId = user.TenantId,
                Roles = assigned == null ? user.Roles : [assigned.Name],
                Groups = user.Groups,
                Claims = user.Claims,
                Audience = user.Audience,
                IsAuthenticated = user.IsAuthenticated
            });
        })
        .WithName("CurrentAgentUser")
        .WithTags(AgentTag);

        return group;
    }
}
