using OpenAgent.Contracts.Configuration;
using Xunit;

namespace OpenAgent.Contracts.Tests.Configuration;

public class McpServerNameTests
{
    private const string Longest = "01234567890123456789012345678901";

    [Theory]
    [InlineData("a", true)]
    [InlineData("local-tools", true)]
    [InlineData("My_MCP-2", true)]
    [InlineData(Longest, true)]
    [InlineData(Longest + "2", false)]
    [InlineData("openagentx", true)]
    [InlineData("openagent", false)]
    [InlineData("OpenAgent", false)]
    [InlineData("openagent_docs", false)]
    [InlineData("openagent-docs", false)]
    [InlineData("mcp.server", false)]
    [InlineData("my server", false)]
    [InlineData("天气服务", false)]
    [InlineData("local-tools\n", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValid_AcceptsOnlyNamesEveryHarnessKeepsUnchanged(string? name, bool expected)
    {
        Assert.Equal(expected, McpServerName.IsValid(name));
    }

    [Theory]
    [InlineData("verification", "verification")]
    [InlineData("mcp.server", "mcp_server")]
    [InlineData("my server", "my_server")]
    [InlineData("天气服务", "____")]
    [InlineData("a~b+c@d:e", "a_b_c_d_e")]
    [InlineData("local-tools\n", "local-tools_")]
    [InlineData("", "server")]
    public void RuntimeName_ReplacesEachCharacterOutsideTheHarnessAlphabet(string stored, string expected)
    {
        Assert.Equal(expected, McpServerName.RuntimeName(stored));
    }

    [Fact]
    public void IsValid_EveryAcceptedNameSurvivesRuntimeNormalization()
    {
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
