using System.Text;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Security;
using OpenAgent.Capabilities.Files.Services;
using Xunit;

namespace OpenAgent.Capabilities.Tests.Files;

public sealed class LocalFileObjectStoreTests
{
    [Fact]
    public async Task FileStore_NewInstanceReadsPersistedSkillAndRejectsEscapingKey()
    {
        string root = Path.Combine(Path.GetTempPath(), "openagent-files-" + Guid.NewGuid().ToString("N"));
        try
        {
            LocalFileObjectStore first = new(root);
            FileObjectReference file = await first.WriteAsync(new()
            {
                FileId = "skill", TenantId = "tenant", UserId = "user", Scope = FileObjectScope.Tenant,
                FileName = "SKILL.md", MediaType = "text/markdown", Sha256 = "test"
            }, new MemoryStream(Encoding.UTF8.GetBytes("persistent skill")), default);
            Assert.True(FileObjectTenantScope.ContainsTenantSharedPartition(file.ObjectKey, "tenant"));
            LocalFileObjectStore second = new(root);
            Assert.Equal("persistent skill", Encoding.UTF8.GetString(await second.ReadAsync(file.ObjectKey, default)));
            Assert.Equal("pers", Encoding.UTF8.GetString(await second.ReadPrefixAsync(file.ObjectKey, 4, default)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => second.ReadAsync("../outside", default));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task CopyToAsync_UsesByteLimitAtExactBoundary()
    {
        string root = Path.Combine(Path.GetTempPath(), "openagent-files-" + Guid.NewGuid().ToString("N"));
        try
        {
            LocalFileObjectStore store = new(root);
            byte[] payload = Encoding.UTF8.GetBytes("0123456789");
            FileObjectReference file = await store.WriteAsync(new()
            {
                FileId = "f", TenantId = "t", UserId = "u", Scope = FileObjectScope.User,
                FileName = "a.txt", MediaType = "text/plain", Sha256 = "hash"
            }, new MemoryStream(payload), default);

            using MemoryStream exact = new();
            await store.CopyToAsync(file.ObjectKey, exact, payload.Length, default);
            Assert.Equal(payload, exact.ToArray());

            using MemoryStream tooSmall = new();
            AgentException error = await Assert.ThrowsAsync<AgentException>(
                () => store.CopyToAsync(file.ObjectKey, tooSmall, payload.Length - 1, default));
            Assert.Equal(AgentErrorCode.InvalidRequest, error.ErrorCode);
            Assert.Equal("File object exceeds the configured byte limit.", error.Message);
            Assert.Equal(0, tooSmall.Length);

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => store.CopyToAsync(file.ObjectKey, Stream.Null, -1, default));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ReadAndCopyAsync_MultiChunkPayload_RoundTripsExactly()
    {
        string root = Path.Combine(Path.GetTempPath(), "openagent-files-" + Guid.NewGuid().ToString("N"));
        try
        {
            LocalFileObjectStore store = new(root);
            byte[] payload = new byte[200_000];
            new Random(5).NextBytes(payload);
            FileObjectReference file = await store.WriteAsync(new()
            {
                FileId = "f", TenantId = "t", UserId = "u", Scope = FileObjectScope.User,
                FileName = "a.bin", MediaType = "application/octet-stream", Sha256 = "hash"
            }, new MemoryStream(payload), default);

            Assert.Equal(payload, await store.ReadAsync(file.ObjectKey, payload.Length, default));
            using MemoryStream copy = new();
            await store.CopyToAsync(file.ObjectKey, copy, payload.Length, default);
            Assert.Equal(payload, copy.ToArray());
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ReadAsync_Bounded_ReturnsExactBytesAndRejectsOverLimit()
    {
        string root = Path.Combine(Path.GetTempPath(), "openagent-files-" + Guid.NewGuid().ToString("N"));
        try
        {
            LocalFileObjectStore store = new(root);
            byte[] payload = Encoding.UTF8.GetBytes("bounded-content");
            FileObjectReference file = await store.WriteAsync(new()
            {
                FileId = "f", TenantId = "t", UserId = "u", Scope = FileObjectScope.User,
                FileName = "a.txt", MediaType = "text/plain", Sha256 = "hash"
            }, new MemoryStream(payload), default);

            Assert.Equal(payload, await store.ReadAsync(file.ObjectKey, payload.Length, default));
            await Assert.ThrowsAsync<AgentException>(
                () => store.ReadAsync(file.ObjectKey, payload.Length - 1, default));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => store.ReadAsync(file.ObjectKey, 0, default));
        }
        finally { Directory.Delete(root, true); }
    }
}
