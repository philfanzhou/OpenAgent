using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Engine.Host.Security;

internal static class RoleAccessIdentity
{
    internal static SsoIdentity? Read(ClaimsPrincipal principal)
    {
        ClaimsIdentity? identity = GetBearerIdentity(principal);
        string? issuer = identity?.FindFirst("iss")?.Value;
        string? subject = identity?.FindFirst("sub")?.Value;
        return issuer is { Length: <= 512 } && !string.IsNullOrWhiteSpace(issuer) && !issuer.Contains('\0')
            && subject is { Length: <= 255 } && !string.IsNullOrWhiteSpace(subject) && !subject.Contains('\0')
            ? new SsoIdentity(issuer, subject)
            : null;
    }

    internal static string DisplayName(ClaimsPrincipal principal, SsoIdentity sso)
    {
        ClaimsIdentity? identity = GetBearerIdentity(principal);
        string? username = identity?.FindFirst("preferred_username")?.Value
            ?? identity?.FindFirst("username")?.Value
            ?? identity?.Name;
        return username is { Length: <= 256 } && !string.IsNullOrWhiteSpace(username) && !username.Contains('\0')
            ? username
            : sso.Subject;
    }

    internal static bool CanManage(ClaimsPrincipal principal)
    {
        ClaimsIdentity? identity = GetBearerIdentity(principal);
        if (identity is null || Read(principal) is null)
        {
            return false;
        }

        return AgentRoleClaims.Read(new ClaimsPrincipal(identity)).Contains("Admin", StringComparer.OrdinalIgnoreCase)
            || identity.Claims
                .Where(claim => claim.Type is "scope" or "scp" or "permissions")
                .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Contains("agent.roles.manage", StringComparer.OrdinalIgnoreCase);
    }

    private static ClaimsIdentity? GetBearerIdentity(ClaimsPrincipal principal) =>
        principal.Identities.FirstOrDefault(identity => identity.IsAuthenticated
            && identity.AuthenticationType == JwtBearerDefaults.AuthenticationScheme);
}
