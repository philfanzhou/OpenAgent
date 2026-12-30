using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using OpenAgent.Router.Middleware;
using Xunit;

namespace OpenAgent.Router.Tests.Middleware;

public class RouterCachePolicyAndSnapshotTests
{
    [Theory]
    [InlineData("/api/v1/agent/chat/stream", true)]
    [InlineData("/api/v1/agent/chat/stream/", true)]
    [InlineData("/api/v1/agent/chat/STREAM", true)]
    [InlineData("/api/v1/agent/chat/sse///", true)]
    [InlineData("/api/v1/agent/chat//stream//", true)]
    [InlineData("/stream", true)]
    [InlineData("/api/v1/agent/chat/stream/extra", false)]
    [InlineData("/api/v1/agent/chat", false)]
    [InlineData("/", false)]
    [InlineData("", false)]
    public void IsStreamingRequest_LastNonEmptySegmentClassification_MatchesPolicy(string path, bool expected)
    {
        DefaultHttpContext context = new();
        context.Request.Path = path;

        Assert.Equal(expected, RouterCachePolicy.IsStreamingRequest(context.Request));
    }

    [Fact]
    public void IsStreamingRequest_AcceptHeaderVariants_ChecksEachValue()
    {
        DefaultHttpContext streaming = new();
        streaming.Request.Path = "/api/v1/agent/chat";
        streaming.Request.Headers.Accept = new StringValues(["application/json", "TEXT/EVENT-STREAM; charset=utf-8"]);
        Assert.True(RouterCachePolicy.IsStreamingRequest(streaming.Request));

        DefaultHttpContext nonStreaming = new();
        nonStreaming.Request.Path = "/api/v1/agent/chat";
        nonStreaming.Request.Headers.Accept = new StringValues(["text/eventstream", "application/json"]);
        Assert.False(RouterCachePolicy.IsStreamingRequest(nonStreaming.Request));
    }

    [Theory]
    [InlineData("application/json", true)]
    [InlineData("Application/JSON; charset=utf-8", true)]
    [InlineData(" application/json ; charset=utf-8 ", true)]
    [InlineData("application/problem+json", true)]
    [InlineData("+json", true)]
    [InlineData("application/json2", false)]
    [InlineData("text/plain", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsJsonContentType_MediaTypeVariants_ReturnsExpected(string? contentType, bool expected)
    {
        DefaultHttpContext context = new();
        context.Request.ContentType = contentType;

        Assert.Equal(expected, RequestBodySnapshot.IsJsonContentType(context.Request));
    }

    [Fact]
    public async Task Snapshot_DuplicateKeys_PreservesOriginalOrderAmongEqualNames()
    {
        DefaultHttpContext context = new();
        context.Request.ContentType = "application/json";
        byte[] body = Encoding.UTF8.GetBytes("{\"b\":1,\"a\":{\"z\":1,\"y\":2},\"b\":2}");
        context.Request.Body = new MemoryStream(body);

        RequestBodySnapshot snapshot = await RequestBodySnapshot.GetAsync(context, 65536);

        Assert.False(snapshot.IsOversized);
        Assert.Equal("{\"a\":{\"y\":2,\"z\":1},\"b\":1,\"b\":2}", Encoding.UTF8.GetString(snapshot.CanonicalBody));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(snapshot.CanonicalBody)).ToLowerInvariant(), snapshot.Digest);
    }

    [Theory]
    [InlineData("public", true)]
    [InlineData("public, no-store =x", true)]
    [InlineData("public, no-store=", false)]
    [InlineData("public, no-store=xyz", false)]
    [InlineData("public, NO-CACHE", false)]
    [InlineData(", , public , ", true)]
    [InlineData("no-public", false)]
    public void IsQueryResponseCacheable_DirectiveBoundaries_MatchCachePolicy(string cacheControl, bool expected)
    {
        DefaultHttpContext context = new();
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/json";
        context.Response.Headers.CacheControl = cacheControl;

        Assert.Equal(expected, RouterCachePolicy.IsQueryResponseCacheable(context.Response));
    }

    [Fact]
    public void RouteAndRequestDigests_UseSortedQueryAndFirstHeaderValues()
    {
        DefaultHttpContext context = new();
        context.Request.Method = "post";
        context.Request.Path = "/API/V1/Test";
        context.Request.QueryString = new QueryString("?b=2&b=1&a=x%20y");
        context.Request.Headers["X-Agent-Id"] = new StringValues(["agent-1", "agent-2"]);
        context.Request.Headers["X-Conversation-Id"] = new StringValues(["conv-1", "conv-2"]);
        var snapshot = new RequestBodySnapshot(false, [1], "abc");

        string route = RouterCacheKeyFactory.GetRouteIdentity(context.Request);
        string digest = RouterCacheKeyFactory.GetRequestDigest(context.Request, snapshot);

        Assert.Equal("POST:/api/v1/test?a=x%20y&b=1&b=2", route);
        string expectedMaterial = "abc\nagent-1\nconv-1";
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(expectedMaterial))).ToLowerInvariant(),
            digest);
    }

    [Fact]
    public void GetRouteIdentity_NoQuery_ReturnsMethodAndLowercasePath()
    {
        DefaultHttpContext context = new();
        context.Request.Method = "GET";
        context.Request.Path = "/API/V1/Agent/Agents";

        Assert.Equal("GET:/api/v1/agent/agents", RouterCacheKeyFactory.GetRouteIdentity(context.Request));
    }
}
