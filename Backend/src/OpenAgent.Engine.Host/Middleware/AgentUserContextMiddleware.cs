using OpenAgent.Contracts.Requests;
using OpenAgent.Engine.Host.Security;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Hosting.Security;

namespace OpenAgent.Engine.Host.Middleware;

internal sealed class AgentUserContextMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<AgentUserContextMiddleware> _logger;
    private readonly IRoleAccessStore? _roles;
    public AgentUserContextMiddleware(
        RequestDelegate next,
        ILogger<AgentUserContextMiddleware> logger, IRoleAccessStore? roles = null)
    {
        _roles = roles;
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        string traceId = TraceIdResolver.Resolve(context);
        AgentUserContext user = await BuildUserContextAsync(context).ConfigureAwait(false);
        if (RequiresTenant(context.Request.Path)
            && user.IsAuthenticated
            && string.IsNullOrWhiteSpace(user.TenantId))
        {
            throw new TenantDataIsolationException(
                null,
                null,
                "TenantId is required but not provided");
        }
        if (RequiresTenant(context.Request.Path)
            && user.IsAuthenticated
            && string.IsNullOrWhiteSpace(user.UserId))
        {
            throw new AgentException(
                AgentErrorCode.PermissionDenied,
                "Authenticated user identity is required.");
        }
        context.Features.Set<IAgentUserContext>(user);
        context.Features.Set(new AgentRequestFeature(traceId, user));

        using IDisposable? scope = _logger.BeginScope(new Dictionary<string, object?>
        {
            ["TraceId"] = traceId,
            ["TenantId"] = user.TenantId,
            ["UserId"] = user.UserId
        });
        await _next(context).ConfigureAwait(false);
    }

    private async Task<AgentUserContext> BuildUserContextAsync(HttpContext context)
    {
        string? tenant = TenantIdentityResolver.Resolve(context.User, context.Request.Headers);
        var (sso, basic) = RoleAccessIdentity.Resolve(context.User, tenant);
        if (context.Features.Get<ChannelUser>() is { } employee)
            return RequestIdentity.Create(context.User, tenant, ResolveAudience(context), employee.Identity);

        AccessRole? role = null;
        if (_roles != null && !string.IsNullOrWhiteSpace(tenant) && (sso ?? basic) is { } identity
            && (context.Request.Path.StartsWithSegments("/api/v1/agent/current-roles")
                || HttpMethods.IsPost(context.Request.Method) && context.Request.Path.StartsWithSegments("/api/v1/agent")))
        {
            role = await _roles.GetAssignedRoleAsync(tenant, identity, context.RequestAborted).ConfigureAwait(false);
        }
        return RequestIdentity.Create(context.User, tenant, ResolveAudience(context), sso, basic, role);
    }

    private static IReadOnlyList<string> ResolveAudience(HttpContext context)
    {
        if (context.Items.TryGetValue("Audience", out object? audience)
            && audience is IEnumerable<string> values)
        {
            List<string> result = [];
            HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
            foreach (string? value in values)
            {
                if (!string.IsNullOrWhiteSpace(value) && seen.Add(value))
                {
                    result.Add(value);
                }
            }

            return result.AsReadOnly();
        }

        List<string> parsed = [];
        HashSet<string> parsedSet = new(StringComparer.OrdinalIgnoreCase);
        foreach (string? headerValue in context.Request.Headers["X-Agent-Audience"])
        {
            if (string.IsNullOrEmpty(headerValue))
            {
                continue;
            }

            foreach (string value in headerValue.Split(
                ',',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (parsedSet.Add(value))
                {
                    parsed.Add(value);
                }
            }
        }

        return parsed.AsReadOnly();
    }

    private static bool RequiresTenant(PathString path) =>
        path.StartsWithSegments("/api/v1/agent")
        || path.StartsWithSegments("/api/v1/admin");
}

internal sealed record AgentRequestFeature(
    string TraceId,
    IAgentUserContext User);

internal static class AgentRequestFeatureExtensions
{
    internal static AgentRequestFeature GetAgentRequest(this HttpContext context) =>
        context.Features.Get<AgentRequestFeature>()
        ?? throw new InvalidOperationException("Agent request middleware has not run.");
}
