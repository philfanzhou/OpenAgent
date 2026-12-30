using System.Security.Claims;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Hosting.Security;
using OpenAgent.Router.Observability;

namespace OpenAgent.Router.Security;

public class JwtUserContextMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<JwtUserContextMiddleware> _logger;
    public JwtUserContextMiddleware(
        RequestDelegate next,
        ILogger<JwtUserContextMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        IAgentUserContext userContext;

        if (context.User?.Identity?.IsAuthenticated == true)
        {
            string? tenantId = TenantIdentityResolver.ResolveClaimsOnly(context.User);

            if (RequiresTenant(context.Request.Path)
                && string.IsNullOrWhiteSpace(tenantId))
            {
                // 交给共享的全局异常处理中间件，输出统一 ProblemDetails（含 traceId）。
                throw new AgentException(
                    AgentErrorCode.TenantNotFound,
                    "A tenant identifier is required for this request.");
            }

            userContext = RequestIdentity.Create(context.User, tenantId, ReadAudiences(context.User),
                context.Features.Get<ChannelUser>()?.Identity);
            if (RequiresTenant(context.Request.Path) && string.IsNullOrWhiteSpace(userContext.UserId))
                throw new AgentException(AgentErrorCode.PermissionDenied, "Authenticated user identity is required.");

            RouterLog.AuthenticatedUserContextCreated(_logger, userContext.UserId, tenantId,
                userContext.Roles.Count, userContext.Groups.Count, userContext.Audience.Count);
        }
        else
        {
            userContext = new AgentUserContext { UserId = "anonymous", Audience = ["router"], IsAuthenticated = false };
        }

        context.Features.Set(userContext);
        await _next(context).ConfigureAwait(false);
    }

    private static string[] ReadAudiences(ClaimsPrincipal principal)
    {
        List<string>? values = null;
        foreach (Claim claim in principal.Claims)
        {
            if (claim.Type.Equals("aud", StringComparison.OrdinalIgnoreCase))
            {
                values ??= [];
                values.Add(claim.Value);
            }
        }

        return values?.ToArray() ?? [];
    }

    private static bool RequiresTenant(PathString path) =>
        path.StartsWithSegments("/api/v1/agent")
        || path.StartsWithSegments("/api/v1/admin");
}
