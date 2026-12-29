using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using OpenAgent.Application.Tests.TestDoubles;
using OpenAgent.Contracts.Requests;
using OpenAgent.Engine.Host.Endpoints.Files;
using Xunit;
using static OpenAgent.Engine.Tests.Hosting.SseToolStreamingTests;

namespace OpenAgent.Engine.Tests.Hosting;

public sealed class RequestValidationTests
{
    [Theory]
    [InlineData("chat", """{"message":"hi","fileIds":null}""")]
    [InlineData("chat/stream", """{"message":"hi","fileIds":null}""")]
    [InlineData("chat", """{"message":"hi","context":{"agentId":42}}""")]
    [InlineData("chat/intent", """{"message":"hi","context":{"runtimeId":[]}}""")]
    [InlineData("chat/stream", """{"message":"hi","context":{"clientType":false}}""")]
    [InlineData("files", "{}")]
    public async Task Post_InvalidInput_ReturnsProblemBeforeStreaming(string route, string json)
    {
        await using StreamingHost host = await StreamingHost.StartAsync(
            new ToolInvokingDriver([], completion: "unexpected"),
            configureApplication: app => app.MapGroup("/api/v1/agent").MapFileAssets(),
            useConversationRuns: true);
        using var body = new StringContent(json, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await host.Client.PostAsync("/api/v1/agent/" + route, body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        JsonElement problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((int)AgentErrorCode.InvalidRequest, problem.GetProperty("errorCode").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(problem.GetProperty("traceId").GetString()));
    }
}
