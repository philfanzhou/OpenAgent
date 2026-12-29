using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Engine.Hosting.Security;

public static class TenantIdentityResolver
{
    private const string TenantIdClaimType = "tenant_id";
    private const string TenantIdAliasClaimType = "tid";
    private const string ConflictingTenantClaimsMessage = "Authenticated identity contains conflicting tenant claims.";
    private const string ConflictingTenantHeadersMessage = "Request contains conflicting tenant headers.";

    public static string? Resolve(
        ClaimsPrincipal principal,
        IHeaderDictionary headers)
    {
        string? claimTenantId = ResolveClaimsOnly(principal);
        string? headerTenantId = ResolveHeader(headers);

        if (claimTenantId != null
            && headerTenantId != null
            && !string.Equals(claimTenantId, headerTenantId, StringComparison.Ordinal))
        {
            throw new AgentException(
                AgentErrorCode.TenantMismatch,
                "Authenticated tenant does not match X-Tenant-Id.");
        }

        return claimTenantId;
    }

    public static string? ResolveClaimsOnly(ClaimsPrincipal principal)
    {
        string? resolved = null;
        foreach (Claim claim in principal.Claims)
        {
            if (claim.Type is TenantIdClaimType or TenantIdAliasClaimType)
            {
                Merge(ref resolved, claim.Value, ConflictingTenantClaimsMessage);
            }
        }

        return resolved;
    }

    private static string? ResolveHeader(IHeaderDictionary headers)
    {
        string? resolved = null;
        foreach (string? value in headers["X-Tenant-Id"])
        {
            Merge(ref resolved, value, ConflictingTenantHeadersMessage);
        }

        foreach (string? value in headers["X-TenantId"])
        {
            Merge(ref resolved, value, ConflictingTenantHeadersMessage);
        }

        return resolved;
    }

    private static void Merge(ref string? resolved, string? value, string conflictMessage)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        string trimmed = value.Trim();
        if (resolved is null)
        {
            resolved = trimmed;
            return;
        }

        if (!string.Equals(resolved, trimmed, StringComparison.Ordinal))
        {
            throw new AgentException(AgentErrorCode.TenantMismatch, conflictMessage);
        }
    }
}
