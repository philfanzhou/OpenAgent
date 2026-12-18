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

    public static string? Resolve(
        ClaimsPrincipal principal,
        IHeaderDictionary headers)
    {
        string? claimTenantId = ResolveSingle(
            principal.Claims
                .Where(claim => claim.Type is TenantIdClaimType or TenantIdAliasClaimType)
                .Select(claim => claim.Value),
            ConflictingTenantClaimsMessage);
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

    public static string? ResolveClaimsOnly(ClaimsPrincipal principal) => ResolveSingle(
        principal.Claims
            .Where(claim => claim.Type is TenantIdClaimType or TenantIdAliasClaimType)
            .Select(claim => claim.Value),
        ConflictingTenantClaimsMessage);

    private static string? ResolveHeader(IHeaderDictionary headers) => ResolveSingle(
        headers["X-Tenant-Id"].Concat(headers["X-TenantId"]),
        "Request contains conflicting tenant headers.");

    private static string? ResolveSingle(IEnumerable<string?> values, string conflictMessage)
    {
        string[] distinct = values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (distinct.Length > 1)
        {
            throw new AgentException(AgentErrorCode.TenantMismatch, conflictMessage);
        }

        return distinct.SingleOrDefault();
    }
}
