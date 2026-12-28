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
        string expectedTenant = tenantId ?? "";
        foreach (ClaimsIdentity identity in principal.Identities)
        {
            if (identity.IsAuthenticated
                && identity.AuthenticationType == BasicAuthenticationHandler.SchemeName
                && identity.HasClaim("basic_verified", "true") && identity.HasClaim("tenant_id", expectedTenant)
                && identity.HasClaim("sub", userId))
            {
                return new SsoIdentity("urn:openagent:basic", userId);
            }
        }

        return null;
    }

    internal static SsoIdentity? Read(ClaimsPrincipal principal)
    {
        ClaimsIdentity? identity = GetBearerIdentity(principal);
        string? issuer = null;
        string? subject = null;
        if (identity is not null)
        {
            foreach (Claim claim in identity.Claims)
            {
                if (issuer is null && claim.Type.Equals("iss", StringComparison.OrdinalIgnoreCase)) issuer = claim.Value;
                else if (subject is null && claim.Type.Equals("sub", StringComparison.OrdinalIgnoreCase)) subject = claim.Value;
            }
        }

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
        if (identity == null) return null;

        string? email = null;
        string? emailVerified = null;
        int emailCount = 0;
        int verifiedCount = 0;
        foreach (Claim claim in identity.Claims)
        {
            if (claim.Type.Equals("email", StringComparison.OrdinalIgnoreCase))
            {
                if (emailCount == 0) email = claim.Value;
                emailCount++;
            }
            else if (claim.Type.Equals("email_verified", StringComparison.OrdinalIgnoreCase))
            {
                if (verifiedCount == 0) emailVerified = claim.Value;
                verifiedCount++;
            }

            if (emailCount > 1 && verifiedCount > 1) break;
        }

        if (emailCount != 1 || verifiedCount != 1 || emailVerified is not ("true" or "True")) return null;

        return email is { Length: <= 256 } && !string.IsNullOrWhiteSpace(email) && !email.Contains('\0')
            ? email
            : null;
    }

    private static ClaimsIdentity? GetBearerIdentity(ClaimsPrincipal principal)
    {
        foreach (ClaimsIdentity identity in principal.Identities)
        {
            if (identity.IsAuthenticated && identity.AuthenticationType == JwtBearerDefaults.AuthenticationScheme)
            {
                return identity;
            }
        }

        return null;
    }
}
