using OpenAgent.Contracts.Configuration;
using Xunit;

namespace OpenAgent.Contracts.Tests.Configuration;

public class McpServerNameTests
{
    // 32 个字符是上限；留给工具名的空间要满足模型服务商对工具名总长 64 的限制。
    private const string Longest = "01234567890123456789012345678901";

    [Theory]
    [InlineData("a", true)]
    [InlineData("local-tools", true)]
    [InlineData("My_MCP-2", true)]
    [InlineData(Longest, true)]
    [InlineData(Longest + "2", false)]
    [InlineData("openagentx", true)]
    [InlineData("docs", true)]
    [InlineData("openagent", false)]
    [InlineData("OpenAgent", false)]
    [InlineData("openagent_docs", false)]
    [InlineData("openagent-docs", false)]
    [InlineData("mcp.server", false)]
    [InlineData("my server", false)]
    [InlineData("天气服务", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValid_AcceptsOnlyNamesEveryHarnessKeepsUnchanged(string? name, bool expected)
    {
        Assert.Equal(expected, McpServerName.IsValid(name));
    }

    [Theory]
    [InlineData("verification", "verification")]
    [InlineData("My-MCP_1", "My-MCP_1")]
    [InlineData("mcp.server", "mcp_server")]
    [InlineData("my server", "my_server")]
    [InlineData("天气服务", "____")]
    [InlineData("服务器A1", "___A1")]
    [InlineData("a~b+c@d:e", "a_b_c_d_e")]
    [InlineData("", "server")]
    public void RuntimeName_ReplacesEachCharacterOutsideTheHarnessAlphabet(string stored, string expected)
    {
        Assert.Equal(expected, McpServerName.RuntimeName(stored));
    }

    [Fact]
    public void RuntimeName_ValidNameIsReturnedAsIs()
    {
        foreach (string name in new[] { "local-tools", "My_MCP-2", Longest })
        {
            Assert.Same(name, McpServerName.RuntimeName(name));
        }
    }

    [Fact]
    public void IsValid_EveryAcceptedNameSurvivesRuntimeNormalization()
    {
        // 合法名称归一后不变，harness 才会按平台发出的原样拼工具名与权限通配。
        for (int code = 0; code < 128; code++)
        {
            string name = ((char)code).ToString() + "x";
            if (McpServerName.IsValid(name))
            {
                Assert.Equal(name, McpServerName.RuntimeName(name));
            }
        }
    }
}
