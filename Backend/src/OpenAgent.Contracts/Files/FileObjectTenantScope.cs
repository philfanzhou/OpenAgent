using System.Security.Cryptography;
using System.Text;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Contracts.Files;

public static class FileObjectTenantScope
{
    public static string CreatePartition(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tenantId))).ToLowerInvariant();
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
        if (!ContainsTenantPartition(objectKey, tenantId))
        {
            return false;
        }

        string normalized = objectKey.Replace('\\', '/');
        return !normalized
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Contains("users", StringComparer.OrdinalIgnoreCase);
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
