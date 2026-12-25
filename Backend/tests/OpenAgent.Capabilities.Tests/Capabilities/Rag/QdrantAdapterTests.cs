using System.Net.Http.Json;
using OpenAgent.Capabilities.Rag;
using OpenAgent.Contracts.Configuration;
using Xunit;

namespace OpenAgent.Capabilities.Tests.Capabilities;

public class QdrantAdapterTests
{
    [Theory]
    [InlineData(null, "default text")]
    [InlineData("", "default text")]
    [InlineData("body", "custom text")]
    [InlineData("missing", "")]
    public void ParseSearchResponse_QueryField_SelectsPayloadContent(string? field, string expected)
    {
        RagInstanceConfig config = new()
        {
            AdapterConfig = field is null ? null : new() { ["query_field"] = field }
        };
        using HttpResponseMessage response = new()
        {
            Content = JsonContent.Create(new
            {
                result = new[] { new { payload = new { content = "default text", body = "custom text" } } }
            })
        };

        Assert.Equal(expected, Assert.Single(new QdrantAdapter().ParseSearchResponse(config, response)).Content);
    }
}
