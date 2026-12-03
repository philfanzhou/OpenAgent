using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Engine.Host.Security;

internal static class RoleAccessIdentity
{
    internal static SsoIdentity? Read(ClaimsPrincipal principal)
    {
        ClaimsIdentity? identity = GetBearerIdentity(principal);
        return Create(identity?.FindFirst("iss")?.Value, identity?.FindFirst("sub")?.Value);
    }

    internal static SsoIdentity? Create(string? issuer, string? subject) =>
        issuer is { Length: <= 512 } && !string.IsNullOrWhiteSpace(issuer) && !issuer.Contains('\0')
            && subject is { Length: <= 255 } && !string.IsNullOrWhiteSpace(subject) && !subject.Contains('\0')
            ? new SsoIdentity(issuer, subject)
            : null;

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

    private static ClaimsIdentity? GetBearerIdentity(ClaimsPrincipal principal) =>
        principal.Identities.FirstOrDefault(identity => identity.IsAuthenticated
            && identity.AuthenticationType == JwtBearerDefaults.AuthenticationScheme);
}
