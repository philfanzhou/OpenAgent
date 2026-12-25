using Microsoft.Extensions.Options;
using OpenAgent.Runtime.OpenCode;
using Xunit;

namespace OpenAgent.Runtime.Tests;

public class AccountMemoryTests
{
    [Fact]
    public async Task ReadAndWriteRejectLinkedSessionRoot()
    {
        if (OperatingSystem.IsWindows()) return;
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var storage = new AccountMemory(Options.Create(new OpenCodeOptions { SessionStateRoot = root }));
            await storage.WriteAsync("a", "b", "first", default);
            var link = Directory.CreateSymbolicLink(Path.Combine(root, "link"), root);
            var linked = new AccountMemory(Options.Create(new OpenCodeOptions { SessionStateRoot = link.FullName }));
            await Assert.ThrowsAsync<IOException>(() => linked.ReadAsync("a", "b", default));
            await Assert.ThrowsAsync<IOException>(() => linked.WriteAsync("a", "b", null, default));
            Assert.Equal("first", await storage.ReadAsync("a", "b", default));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task NotesSurviveRestartAndAreIsolatedByTenantAndUser()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var options = Options.Create(new OpenCodeOptions { SessionStateRoot = root });
            await new AccountMemory(options).WriteAsync("a", "b:c", "first", default);
            var memory = new AccountMemory(options);
            Assert.Equal("first", await memory.ReadAsync("a", "b:c", default));
            Assert.Null(await memory.ReadAsync("a:b", "c", default));
            Assert.Null(await memory.ReadAsync("a", "other", default));
            await memory.WriteAsync("a", "b:c", "second", default);
            Assert.Equal("second", await memory.ReadAsync("a", "b:c", default));
            await memory.WriteAsync("a", "b:c", null, default);
            Assert.Null(await memory.ReadAsync("a", "b:c", default));
        }
        finally { Directory.Delete(root, true); }
    }
}
