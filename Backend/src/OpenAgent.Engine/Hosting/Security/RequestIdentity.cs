using System.Security.Claims;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Engine.Hosting.Security;

/// <summary>Router 与 Engine 使用相同的主体和资料映射。只有平台 API Key 携带机器授权。</summary>
public static class RequestIdentity
{
    public static string Subject(ClaimsPrincipal principal) =>
        principal.FindFirst("sub")?.Value
        ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
        ?? principal.Identity?.Name
        ?? string.Empty;

    public static AgentUserContext Create(ClaimsPrincipal principal, string? tenantId,
        IReadOnlyList<string> audience, SsoIdentity? sso = null, SsoIdentity? basic = null,
        AccessRole? role = null)
    {
        bool key = principal.Identity?.AuthenticationType == ApiKeyAuthenticationHandler.SchemeName;
        return new AgentUserContext
        {
            UserId = Subject(principal),
            Username = principal.FindFirst("preferred_username")?.Value
                ?? principal.FindFirst("username")?.Value ?? principal.Identity?.Name,
            Email = principal.FindFirst("email")?.Value ?? principal.FindFirst(ClaimTypes.Email)?.Value,
            TenantId = tenantId,
            Roles = key ? AgentRoleClaims.Read(principal) : role == null ? [] : [role.Name],
            Groups = key ? principal.Claims.Where(c => c.Type is "groups" or "group")
                .Select(c => c.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : [],
            Claims = principal.Claims
                .Where(c => key || c.Type is "preferred_username" or "username" or "name" or "email"
                    or ClaimTypes.Name or ClaimTypes.Email)
                .GroupBy(c => c.Type, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => string.Join(",", g.Select(c => c.Value)), StringComparer.OrdinalIgnoreCase),
            Audience = audience,
            SsoIdentity = sso,
            VerifiedBasicIdentity = basic,
            IsApiKey = key,
            IsAuthenticated = principal.Identity?.IsAuthenticated == true
        };
    }
}
