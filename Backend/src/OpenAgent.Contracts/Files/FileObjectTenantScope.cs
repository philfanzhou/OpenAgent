using System.Security.Cryptography;
using System.Text;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Contracts.Files;

public static class FileObjectTenantScope
{
    public static string CreatePartition(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(tenantId), hash);
        return Convert.ToHexStringLower(hash);
    }

    public static bool ContainsTenantPartition(string objectKey, string tenantId)
    {
        if (string.IsNullOrWhiteSpace(objectKey) || string.IsNullOrWhiteSpace(tenantId))
        {
            return false;
        }

        string normalized = objectKey.Replace('\\', '/');
        return normalized.Contains(
            $"/tenants/{CreatePartition(tenantId)}/",
            StringComparison.Ordinal);
    }

    public static bool ContainsTenantSharedPartition(string objectKey, string tenantId)
    {
        if (string.IsNullOrWhiteSpace(objectKey) || string.IsNullOrWhiteSpace(tenantId))
        {
            return false;
        }

        string normalized = objectKey.Replace('\\', '/');
        if (!normalized.Contains($"/tenants/{CreatePartition(tenantId)}/", StringComparison.Ordinal))
        {
            return false;
        }

        ReadOnlySpan<char> remaining = normalized.AsSpan();
        while (remaining.Length > 0)
        {
            int slash = remaining.IndexOf('/');
            ReadOnlySpan<char> segment = slash >= 0 ? remaining[..slash] : remaining;
            remaining = slash >= 0 ? remaining[(slash + 1)..] : [];
            if (segment.IsEmpty)
            {
                continue;
            }
            if (segment.Equals("users", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    public static void EnsureTenantPartition(string objectKey, string tenantId)
    {
        if (!ContainsTenantPartition(objectKey, tenantId))
        {
            throw new TenantDataIsolationException(
                tenantId,
                null,
                "File object storage key is outside the tenant partition.");
        }
    }

    public static void EnsureTenantSharedSkillKey(string objectKey, string tenantId)
    {
        if (!ContainsTenantSharedPartition(objectKey, tenantId))
        {
            throw new InvalidOperationException("Skill object storage key is outside the tenant-shared partition.");
        }
    }
}
