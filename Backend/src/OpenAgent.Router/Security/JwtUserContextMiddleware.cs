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
            var userId = context.User.FindFirst("sub")?.Value
                ?? context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? "unknown";
            string? username = context.User.FindFirst("preferred_username")?.Value
                ?? context.User.FindFirst("username")?.Value
                ?? context.User.Identity?.Name;
            string? email = context.User.FindFirst("email")?.Value
                ?? context.User.FindFirst(ClaimTypes.Email)?.Value;

            string? tenantId = TenantIdentityResolver.ResolveClaimsOnly(context.User);

            if (RequiresTenant(context.Request.Path)
                && string.IsNullOrWhiteSpace(tenantId))
            {
                // 交给共享的全局异常处理中间件，输出统一 ProblemDetails（含 traceId）。
                throw new AgentException(
                    AgentErrorCode.TenantNotFound,
                    "A tenant identifier is required for this request.");
            }

            bool apiKey = context.User.Identity?.AuthenticationType == "ApiKey";
            List<string> roles = apiKey ? AgentRoleClaims.Read(context.User) : [];

            var groups = context.User.Claims
                .Where(c => apiKey && c.Type is "groups" or "group")
                .Select(c => c.Value)
                .ToList();

            var claims = context.User.Claims
                .Where(_ => apiKey)
                .GroupBy(c => c.Type)
                .ToDictionary(g => g.Key, g => string.Join(",", g.Select(c => c.Value)));

            var audience = context.User.Claims
                .Where(c => c.Type == "aud")
                .Select(c => c.Value)
                .ToList();

            userContext = new AgentUserContext
            {
                IsApiKey = apiKey,
                UserId = userId,
                Username = username,
                Email = email,
                TenantId = tenantId,
                Groups = groups,
                Roles = roles,
                Claims = claims,
                Audience = audience,
                IsAuthenticated = true
            };

            RouterLog.AuthenticatedUserContextCreated(_logger, userId, tenantId, roles.Count, groups.Count, audience.Count);
        }
        else
        {
            userContext = new AgentUserContext
            {
                UserId = "anonymous",
                TenantId = null,
                Groups = new List<string>(),
                Roles = new List<string>(),
                Claims = new Dictionary<string, string>(),
                Audience = new List<string> { "router" },
                IsAuthenticated = false
            };
        }

        context.Features.Set(userContext);
        context.Items["AgentUserContext"] = userContext;

        await _next(context);
    }

    private static bool RequiresTenant(PathString path) =>
        path.StartsWithSegments("/api/v1/agent")
        || path.StartsWithSegments("/api/v1/admin");
}
