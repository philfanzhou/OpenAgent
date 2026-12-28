using System.Security.Claims;

namespace OpenAgent.Contracts.Security;

public static class AgentRoleClaims
{
    public static List<string> Read(ClaimsPrincipal? principal)
    {
        if (principal is null)
        {
            return [];
        }

        List<string>? roles = null;
        HashSet<string>? seen = null;
        foreach (Claim claim in principal.Claims)
        {
            if (claim.Type is not (ClaimTypes.Role or "roles" or "role"))
            {
                continue;
            }

            string value = claim.Value;
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            roles ??= [];
            seen ??= new(StringComparer.OrdinalIgnoreCase);
            if (seen.Add(value))
            {
                roles.Add(value);
            }
        }

        return roles ?? [];
    }
}
