using System.Security.Claims;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Engine.Hosting.Security;

/// <summary>Router 与 Engine 使用相同的主体和资料映射。普通登录不使用令牌中的权限声明。</summary>
public static class RequestIdentity
{
    public static string Subject(ClaimsPrincipal principal)
    {
        string? sub = null;
        string? nameIdentifier = null;
        foreach (Claim claim in principal.Claims)
        {
            if (sub is null && claim.Type.Equals("sub", StringComparison.OrdinalIgnoreCase))
            {
                sub = claim.Value;
            }
            else if (nameIdentifier is null && claim.Type.Equals(ClaimTypes.NameIdentifier, StringComparison.OrdinalIgnoreCase))
            {
                nameIdentifier = claim.Value;
            }
        }

        return sub ?? nameIdentifier ?? principal.Identity?.Name ?? string.Empty;
    }

    internal static string? LoginName(ClaimsIdentity? identity) =>
        ProfileValue(identity?.FindFirst("preferred_username")?.Value)
        ?? ProfileValue(identity?.FindFirst("username")?.Value);

    private static string? ProfileValue(string? value) =>
        value is { Length: <= 256 } && !string.IsNullOrWhiteSpace(value) && !value.Contains('\0') ? value : null;

    public static AgentUserContext Create(ClaimsPrincipal principal, string? tenantId,
        IReadOnlyList<string> audience, SsoIdentity? sso = null, SsoIdentity? basic = null,
        AccessRole? role = null)
    {
        string? scheme = principal.Identity?.AuthenticationType;
        bool key = scheme is ApiKeyAuthenticationHandler.SchemeName or "service";
        bool scoped = key || scheme == "delegated";
        return new AgentUserContext
        {
            UserId = Subject(principal),
            Username = LoginName(principal.Identity as ClaimsIdentity)
                ?? ProfileValue(principal.Identity?.Name)
                ?? ProfileValue(principal.FindFirst(ClaimTypes.Name)?.Value),
            Email = principal.FindFirst("email")?.Value ?? principal.FindFirst(ClaimTypes.Email)?.Value,
            TenantId = tenantId,
            Roles = scoped ? AgentRoleClaims.Read(principal) : role == null ? [] : [role.Name],
            Groups = key ? ReadGroups(principal) : [],
            Claims = ReadClaims(principal, scoped),
            Audience = audience,
            SsoIdentity = sso,
            VerifiedBasicIdentity = basic,
            IsApiKey = key,
            IsAuthenticated = principal.Identity?.IsAuthenticated == true
        };
    }

    private static string[] ReadGroups(ClaimsPrincipal principal)
    {
        List<string>? groups = null;
        HashSet<string>? seen = null;
        foreach (Claim claim in principal.Claims)
        {
            if (claim.Type is not ("groups" or "group"))
            {
                continue;
            }

            groups ??= [];
            seen ??= new(StringComparer.OrdinalIgnoreCase);
            if (seen.Add(claim.Value))
            {
                groups.Add(claim.Value);
            }
        }

        return groups is null ? [] : groups.ToArray();
    }

    private static Dictionary<string, string> ReadClaims(ClaimsPrincipal principal, bool scoped)
    {
        Dictionary<string, List<string>>? grouped = null;
        foreach (Claim claim in principal.Claims)
        {
            if (!scoped && !IsProfileClaim(claim.Type))
            {
                continue;
            }

            grouped ??= new(StringComparer.OrdinalIgnoreCase);
            if (!grouped.TryGetValue(claim.Type, out List<string>? values))
            {
                values = [];
                grouped.Add(claim.Type, values);
            }
            values.Add(claim.Value);
        }

        Dictionary<string, string> claims = new(grouped?.Count ?? 0, StringComparer.OrdinalIgnoreCase);
        if (grouped is not null)
        {
            foreach (KeyValuePair<string, List<string>> pair in grouped)
            {
                claims.Add(pair.Key, string.Join(",", pair.Value));
            }
        }

        return claims;
    }

    private static bool IsProfileClaim(string type) =>
        type is "oa.direct_scope" or "preferred_username" or "username" or "name" or "email"
            or ClaimTypes.Name or ClaimTypes.Email;
}
