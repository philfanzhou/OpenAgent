using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using OpenAgent.Contracts.Security;
using OpenAgent.Framework.Entities;

namespace OpenAgent.Framework.Security;

public sealed class EfThirdPartyApiKeyIdentityResolver(
    IDbContextFactory<OpenAgentDbContext> contexts)
    : IThirdPartyApiKeyIdentityResolver
{
    public async Task<ThirdPartyApiKeyIdentity?> ResolveAsync(
        string apiKey,
        CancellationToken cancellationToken = default)
    {
        string keyHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(apiKey)));
        await using OpenAgentDbContext database = await contexts
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);
        ThirdPartyApiKeyEntity? credential = await database.ThirdPartyApiKeys
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.KeyHash == keyHash
                    && item.IsEnabled
                    && (item.ExpiresAt == null || item.ExpiresAt > DateTimeOffset.UtcNow),
                cancellationToken)
            .ConfigureAwait(false);
        if (credential == null)
        {
            return null;
        }

        var claims = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["scope"] = credential.Scopes };
        if (credential.ChannelAgent != null || credential.ChannelDomain != null || credential.ChannelIssuer != null)
        {
            if (string.IsNullOrWhiteSpace(credential.ChannelAgent) || string.IsNullOrWhiteSpace(credential.ChannelDomain)
                || string.IsNullOrWhiteSpace(credential.ChannelIssuer)) return null;
            claims[AgentClaimTypes.KeyChannelAgent] = credential.ChannelAgent;
            claims[AgentClaimTypes.KeyChannelDomain] = credential.ChannelDomain;
            claims[AgentClaimTypes.KeyChannelIssuer] = credential.ChannelIssuer;
        }

        return new ThirdPartyApiKeyIdentity
        {
            UserId = credential.UserId,
            Username = credential.Username,
            Email = credential.Email,
            TenantId = credential.TenantId,
            Roles = Split(credential.Roles),
            Groups = Split(credential.Groups),
            Claims = claims,
            Audience = ["openagent-api"]
        };
    }

    private static IReadOnlyList<string> Split(string value) => value
        .Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
