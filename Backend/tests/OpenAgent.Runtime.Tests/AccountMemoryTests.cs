using Microsoft.Extensions.Options;
using OpenAgent.Runtime.OpenCode;
using Xunit;

namespace OpenAgent.Runtime.Tests;

public class AccountMemoryTests
{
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
