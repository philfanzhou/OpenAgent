using System.Security.Cryptography;
using System.Text;
using OpenAgent.Contracts.Files;
using Xunit;

namespace OpenAgent.Contracts.Tests.Files;

public class FileObjectTenantScopeTests
{
    [Fact]
    public void CreatePartition_ReturnsLowercaseSha256Hex()
    {
        string expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("tenant-a"))).ToLowerInvariant();

        Assert.Equal(expected, FileObjectTenantScope.CreatePartition("tenant-a"));
        Assert.Equal(64, expected.Length);
    }

    [Theory]
    [InlineData("skills/pkg.zip", true)]
    [InlineData("myusers/pkg.zip", true)]
    [InlineData(" users/pkg.zip", true)]
    [InlineData("users /pkg.zip", true)]
    [InlineData("users/pkg.zip", false)]
    [InlineData("USERS/pkg.zip", false)]
    [InlineData("dir/USERS/pkg.zip", false)]
    public void ContainsTenantSharedPartition_MatchesExactUsersSegments(string tail, bool expected)
    {
        string partition = FileObjectTenantScope.CreatePartition("tenant-a");
        string key = $"files/tenants/{partition}/{tail}";

        Assert.True(FileObjectTenantScope.ContainsTenantPartition(key, "tenant-a"));
        Assert.Equal(expected, FileObjectTenantScope.ContainsTenantSharedPartition(key, "tenant-a"));
    }

    [Fact]
    public void ContainsTenantSharedPartition_HandlesBackslashesAndEmptySegments()
    {
        string partition = FileObjectTenantScope.CreatePartition("tenant-a");
        string sharedKey = $"\\files\\tenants\\{partition}\\\\skills\\pkg.zip";

        Assert.True(FileObjectTenantScope.ContainsTenantSharedPartition(sharedKey, "tenant-a"));
        Assert.False(FileObjectTenantScope.ContainsTenantSharedPartition("", "tenant-a"));
        Assert.False(FileObjectTenantScope.ContainsTenantSharedPartition(null!, "tenant-a"));
        Assert.False(FileObjectTenantScope.ContainsTenantSharedPartition($"files/tenants/{partition}/skills", "tenant-b"));
    }
}
