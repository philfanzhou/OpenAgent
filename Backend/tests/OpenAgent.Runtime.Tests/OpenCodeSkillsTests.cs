using Microsoft.Extensions.Logging;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Runtime;
using OpenAgent.Runtime.OpenCode;
using Xunit;

namespace OpenAgent.Runtime.Tests;

public sealed class OpenCodeSkillsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "opencode-skills-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Materialize_CreatesSkillEntriesUnderOpenCodeSkillsDirectory()
    {
        string package = CreatePackage("report-writer");
        string workspace = Path.Combine(_root, "ws-1");
        Directory.CreateDirectory(workspace);

        OpenCodeSkills.Materialize(workspace, [new RuntimeSkill("report-writer", package)]);

        string entry = Path.Combine(workspace, ".opencode", "skills", "report-writer", "SKILL.md");
        Assert.True(File.Exists(entry), "SKILL.md must exist in the owned workspace");
        Assert.Contains("Writes reports", File.ReadAllText(entry), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Materialize_SeedsConfigDependencyStubOnlyWhenWorkspaceHasOpenCodeDirectory(int skillCount)
    {
        string workspace = Path.Combine(_root, "ws-config-deps");
        Directory.CreateDirectory(workspace);
        RuntimeSkill[] skills = skillCount == 0 ? [] : [new RuntimeSkill("report-writer", CreatePackage("report-writer"))];

        OpenCodeSkills.Materialize(workspace, skills);

        string modules = Path.Combine(workspace, ".opencode", "node_modules");
        if (skillCount == 0)
        {
            Assert.False(Directory.Exists(Path.Combine(workspace, ".opencode")));
            return;
        }
        // 工作区出现 .opencode 后 OpenCode 会对它做后台依赖安装，空壳让安装成为空操作。
        Assert.Empty(Directory.GetFileSystemEntries(modules));
    }

    [Fact]
    public void Materialize_MultipleSkills_KeepSeparateEntries()
    {
        string first = CreatePackage("alpha-skill");
        string second = CreatePackage("beta-skill");
        string workspace = Path.Combine(_root, "ws-2");
        Directory.CreateDirectory(workspace);

        OpenCodeSkills.Materialize(workspace, [new RuntimeSkill("alpha-skill", first), new RuntimeSkill("beta-skill", second)]);

        Assert.True(File.Exists(Path.Combine(workspace, ".opencode", "skills", "alpha-skill", "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(workspace, ".opencode", "skills", "beta-skill", "SKILL.md")));
    }

    [Fact]
    public void Materialize_RematerializeIntoReusedWorkspace_IsIdempotentAndRefreshesContent()
    {
        // A persisted process keeps its home across idle recycling; the next turn
        // rematerializes the same packages into the existing workspace. This must
        // not throw (the old overwrite:false copy failed with IOException) and must
        // pick up package content changes.
        string package = CreatePackage("reuse-skill");
        string workspace = Path.Combine(_root, "ws-reuse");
        Directory.CreateDirectory(workspace);
        OpenCodeSkills.Materialize(workspace, [new("reuse-skill", package)]);
        File.WriteAllText(Path.Combine(package, "SKILL.md"), "updated body");

        OpenCodeSkills.Materialize(workspace, [new("reuse-skill", package)]);

        Assert.Contains("updated body",
            File.ReadAllText(Path.Combine(workspace, ".opencode", "skills", "reuse-skill", "SKILL.md")),
            StringComparison.Ordinal);
    }

    [Fact]
    public void Materialize_WorkspaceMutationDoesNotModifyCachedPackage()
    {
        string package = CreatePackage("safe");
        string workspace = Path.Combine(_root, "copy");
        OpenCodeSkills.Materialize(workspace, [new("safe", package)]);
        File.WriteAllText(Path.Combine(workspace, ".opencode", "skills", "safe", "SKILL.md"), "changed");
        Assert.Contains("Writes reports", File.ReadAllText(Path.Combine(package, "SKILL.md")));
    }

    [OpenCodeUnixFact]
    public void Materialize_DestinationReplacedByLink_RejectsInsteadOfWritingThrough()
    {
        // A harness-controlled workspace file must not be followed by the overwrite copy.
        string package = CreatePackage("safe");
        string outside = CreatePackage("outside-target");
        string workspace = Path.Combine(_root, "ws-link-target");
        OpenCodeSkills.Materialize(workspace, [new("safe", package)]);
        string destination = Path.Combine(workspace, ".opencode", "skills", "safe", "SKILL.md");
        File.Delete(destination);
        File.CreateSymbolicLink(destination, Path.Combine(outside, "SKILL.md"));

        Assert.Throws<IOException>(() =>
            OpenCodeSkills.Materialize(workspace, [new("safe", package)]));
        // The linked target outside the workspace stays untouched.
        Assert.Contains("Writes reports", File.ReadAllText(Path.Combine(outside, "SKILL.md")));
    }
    [OpenCodeUnixTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MaterializeAndFingerprint_LinkInsidePackageOrPackageRoot_RejectWithoutReadingTarget(bool rootLink)
    {
        string package = CreatePackage("safe");
        string outside = CreatePackage("outside");
        string source = package;
        if (rootLink)
        {
            source = Path.Combine(_root, "linked-package");
            Directory.CreateSymbolicLink(source, outside);
        }
        else
        {
            File.CreateSymbolicLink(Path.Combine(package, "linked.md"), Path.Combine(outside, "SKILL.md"));
        }
        string workspace = Path.Combine(_root, "linked-workspace");
        Assert.Throws<IOException>(() => OpenCodeSkills.Materialize(workspace, [new("safe", source)]));
        await Assert.ThrowsAsync<IOException>(() => OpenCodeSkills.FingerprintAsync([new("safe", source)], CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(workspace, ".opencode", "skills", "safe", "linked.md")));
        Assert.True(File.Exists(Path.Combine(outside, "SKILL.md")));
    }

    [Fact]
    public void Materialize_Cancelled_DoesNotCopyPackage()
    {
        string package = CreatePackage("safe");
        string workspace = Path.Combine(_root, "cancelled");
        Assert.Throws<OperationCanceledException>(() =>
            OpenCodeSkills.Materialize(workspace, [new("safe", package)], new CancellationToken(true)));
        Assert.False(Directory.Exists(workspace));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("bad\\name")]
    public void Materialize_PathSeparatorInName_Rejected(string name)
    {
        string package = CreatePackage("safe");
        string workspace = Path.Combine(_root, "ws-3");
        Directory.CreateDirectory(workspace);

        Assert.Throws<InvalidOperationException>(() =>
            OpenCodeSkills.Materialize(workspace, [new RuntimeSkill(name, package)]));
        Assert.False(Directory.Exists(Path.Combine(workspace, ".opencode", "skills", "..")));
    }

    [Fact]
    public void Materialize_MissingPackageDirectory_Fails()
    {
        string workspace = Path.Combine(_root, "ws-4");
        Directory.CreateDirectory(workspace);

        Assert.Throws<InvalidOperationException>(() =>
            OpenCodeSkills.Materialize(workspace, [new RuntimeSkill("ghost", Path.Combine(_root, "missing"))]));
    }

    [Fact]
    public async Task Fingerprint_ContentAndNamesInvalidateButPackageLocationDoesNot()
    {
        string package = CreatePackage("example");
        string first = await OpenCodeSkills.FingerprintAsync([new("example", package)], CancellationToken.None);
        string workspace = Path.Combine(_root, "snapshot");
        OpenCodeSkills.Materialize(workspace, [new("example", package)]);
        string copy = Path.Combine(workspace, ".opencode", "skills", "example");
        Assert.Equal(first, await OpenCodeSkills.FingerprintAsync([new("example", copy)], CancellationToken.None));
        Assert.NotEqual(first, await OpenCodeSkills.FingerprintAsync([new("renamed", package)], CancellationToken.None));
        await File.AppendAllTextAsync(Path.Combine(package, "SKILL.md"), "Changed content");
        Assert.NotEqual(first, await OpenCodeSkills.FingerprintAsync([new("example", package)], CancellationToken.None));
        Directory.Delete(package, recursive: true);
        Assert.Contains("Writes reports", await File.ReadAllTextAsync(Path.Combine(copy, "SKILL.md")));
    }

    private string CreatePackage(string name)
    {
        string package = Path.Combine(_root, "packages", name);
        Directory.CreateDirectory(package);
        File.WriteAllText(Path.Combine(package, "SKILL.md"), $"""
            ---
            name: {name}
            description: Writes reports from templates.
            ---

            # Skill body
            """);
        return package;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // 符号链接目录在部分平台删除语义不同；测试残留交给系统临时目录清理。
        }
    }
}

public sealed class AcpSessionMcpTests
{
    private const string Endpoint = "https://example.test/mcp";

    [Fact]
    public void Map_ProducesRemoteEntriesForHttpAndSseServers()
    {
        OpenAgent.Runtime.Acp.Protocol.McpServer[] mapped = AcpSessionMcp.Map(
        [
            new RuntimeMcpServer("localmcp", "http://127.0.0.1:9/mcp", "http"),
            new RuntimeMcpServer("events", "http://127.0.0.1:9/sse", "sse")
        ], new CapturingLogger(), "trace");

        Assert.Equal(2, mapped.Length);
        Assert.Equal("localmcp", mapped[0].Name);
        Assert.Equal("http", mapped[0].Type);
        Assert.NotNull(mapped[0].Headers);
        Assert.Empty(mapped[0].Headers!);
        Assert.Equal("http://127.0.0.1:9/mcp", mapped[0].Url);
        Assert.Equal("sse", mapped[1].Type);
    }

    [Fact]
    public void Map_EmptyOrNull_ReturnsNoEntries()
    {
        Assert.Empty(AcpSessionMcp.Map(null, new CapturingLogger(), "trace"));
        Assert.Empty(AcpSessionMcp.Map([], new CapturingLogger(), "trace"));
    }

    // OpenCode 与 Pi 适配器都把服务器名中 [A-Za-z0-9_-] 以外的字符逐个换成 "_" 后再拼工具名。
    [Theory]
    [InlineData("verification", "verification")]
    [InlineData("Verification", "Verification")]
    [InlineData("My-MCP", "My-MCP")]
    [InlineData("mcp.server", "mcp_server")]
    [InlineData("my server", "my_server")]
    [InlineData("天气服务", "____")]
    [InlineData("", "server")]
    public void Map_UsesTheNameHarnessesBuildToolNamesFrom(string stored, string expected)
    {
        OpenAgent.Runtime.Acp.Protocol.McpServer[] mapped = AcpSessionMcp.Map(
            [new RuntimeMcpServer(stored, Endpoint, "http")], new CapturingLogger(), "trace");

        Assert.Equal(expected, Assert.Single(mapped).Name);
    }

    [Fact]
    public void Map_DuplicateNameAfterNormalization_KeepsFirstAndWarns()
    {
        CapturingLogger logger = new();

        OpenAgent.Runtime.Acp.Protocol.McpServer[] mapped = AcpSessionMcp.Map(
        [
            new RuntimeMcpServer("a.b", "https://first.test/mcp", "http"),
            new RuntimeMcpServer("a b", "https://second.test/mcp", "http")
        ], logger, "trace-1");

        OpenAgent.Runtime.Acp.Protocol.McpServer server = Assert.Single(mapped);
        Assert.Equal("a_b", server.Name);
        Assert.Equal("https://first.test/mcp", server.Url);
        (LogLevel level, EventId eventId, string message) = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Equal(new EventId(4508), eventId);
        Assert.Contains("TraceId=trace-1", message);
        Assert.Contains("Reason=DuplicateName", message);
    }

    // "openagent" 会顶掉平台工具桥，扩展名会被事件映射当成平台工具；大小写不敏感。
    [Theory]
    [InlineData("openagent")]
    [InlineData("OpenAgent")]
    [InlineData("openagent_docs")]
    [InlineData("openagent-docs")]
    public void Map_ReservedName_IsNotPassedToHarness(string name)
    {
        CapturingLogger logger = new();

        Assert.Empty(AcpSessionMcp.Map([new RuntimeMcpServer(name, Endpoint, "http")], logger, "trace"));

        Assert.Contains("Reason=ReservedName", Assert.Single(logger.Entries).Message);
    }

    [Fact]
    public void Names_MatchTheEntriesMapPassesToTheHarness()
    {
        RuntimeMcpServer[] servers =
        [
            new("mcp.server", Endpoint, "http"),
            new("openagent", Endpoint, "http"),
            new("mcp server", Endpoint, "http")
        ];

        Assert.Equal("mcp_server", Assert.Single(AcpSessionMcp.Names(servers)));
        Assert.Equal("mcp_server", Assert.Single(AcpSessionMcp.Map(servers, new CapturingLogger(), "trace")).Name);
    }
}
