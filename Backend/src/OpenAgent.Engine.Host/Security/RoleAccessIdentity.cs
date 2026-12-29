using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Hosting.Security;

namespace OpenAgent.Engine.Host.Security;

internal static class RoleAccessIdentity
{
    internal static (SsoIdentity? Sso, SsoIdentity? Basic) Resolve(ClaimsPrincipal principal, string? tenant)
    {
        var sso = Read(principal);
        return sso != null ? (sso, null) : (null, ReadBasic(principal, RequestIdentity.Subject(principal), tenant));
    }

    internal static SsoIdentity? ReadBasic(ClaimsPrincipal principal, string userId, string? tenantId)
    {
        return principal.Identities.Any(identity => identity.IsAuthenticated
            && identity.AuthenticationType == BasicAuthenticationHandler.SchemeName
            && identity.HasClaim("basic_verified", "true") && identity.HasClaim("tenant_id", tenantId ?? "")
            && identity.HasClaim("sub", userId))
            ? new SsoIdentity("urn:openagent:basic", userId) : null;
    }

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

    internal static string LoginName(ClaimsPrincipal principal, SsoIdentity sso)
    {
        ClaimsIdentity? identity = GetBearerIdentity(principal);
        return RequestIdentity.LoginName(identity)
            ?? (identity == null && sso.Issuer == "urn:openagent:basic" ? sso.Subject : string.Empty);
    }

    // Only an email address the identity provider verified may be stored or matched with a pre-assignment.
    internal static string? VerifiedEmail(ClaimsPrincipal principal)
    {
        ClaimsIdentity? identity = GetBearerIdentity(principal);
        if (identity == null || identity.FindAll("email").Take(2).ToArray() is not [var address]
            || identity.FindAll("email_verified").Take(2).ToArray() is not [{ Value: "true" or "True" }])
            return null;

        string email = address.Value;
        return email.Length <= 256 && !string.IsNullOrWhiteSpace(email) && !email.Contains('\0')
            ? email
            : null;
    }

    private static ClaimsIdentity? GetBearerIdentity(ClaimsPrincipal principal) =>
        principal.Identities.FirstOrDefault(identity => identity.IsAuthenticated
            && identity.AuthenticationType == JwtBearerDefaults.AuthenticationScheme);
}
