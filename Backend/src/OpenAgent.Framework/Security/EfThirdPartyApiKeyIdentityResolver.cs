using System.Buffers;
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
        int apiKeyByteCount = Encoding.UTF8.GetByteCount(apiKey);
        byte[]? rented = null;
        Span<byte> utf8 = apiKeyByteCount <= 512 ? stackalloc byte[512] : (rented = ArrayPool<byte>.Shared.Rent(apiKeyByteCount));
        string keyHash;
        try
        {
            int written = Encoding.UTF8.GetBytes(apiKey.AsSpan(), utf8);
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(utf8[..written], hash);
            keyHash = Convert.ToHexString(hash);
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
        }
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

        return new ThirdPartyApiKeyIdentity
        {
            UserId = credential.UserId,
            Username = credential.Username,
            Email = credential.Email,
            TenantId = credential.TenantId,
            Roles = Split(credential.Roles),
            Groups = Split(credential.Groups),
            Claims = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["scope"] = credential.Scopes
            },
            Audience = ["openagent-api"]
        };
    }

    private static IReadOnlyList<string> Split(string value) => value
        .Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
