using System.Diagnostics;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Hosting.Errors;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public class AgentProblemDetailsTests
{
    [Fact]
    public void ToSymbolicName_AllDefinedAndUnnamedCodes_MatchReferenceKebabCase()
    {
        foreach (int raw in Enum.GetValues<AgentErrorCode>().Select(c => (int)c).Concat(new[] { -1, 99999 }))
        {
            var code = (AgentErrorCode)raw;
            StringBuilder reference = new();
            foreach (char ch in code.ToString())
            {
                if (char.IsUpper(ch) && reference.Length > 0) reference.Append('-');
                reference.Append(char.ToLowerInvariant(ch));
            }

            Assert.Equal(reference.ToString(), AgentProblemDetails.ToSymbolicName(code));
        }
    }

    [Theory]
    [InlineData("valid-1", true)]
    [InlineData("a", true)]
    public void ResolveTraceId_AcceptsValidHeaderAndCachesResult(string supplied, bool useHeader)
    {
        Activity? previous = Activity.Current;
        Activity.Current = null;
        try
        {
            DefaultHttpContext ctx = new();
            ctx.TraceIdentifier = "fallback-trace-1";
            if (useHeader) ctx.Request.Headers["X-Trace-Id"] = supplied;

            string first = AgentProblemDetails.ResolveTraceId(ctx);
            ctx.Request.Headers["X-Trace-Id"] = "second-call-different";
            string second = AgentProblemDetails.ResolveTraceId(ctx);

            Assert.Equal(supplied, first);
            Assert.Equal(first, second);
        }
        finally
        {
            Activity.Current = previous;
        }
    }

    [Theory]
    [InlineData("bad trace!", "fallback-trace-2")]
    [InlineData("with!punct", "fallback-trace-2")]
    public void ResolveTraceId_RejectsInvalidCharacters_FallsBackToTraceIdentifier(string supplied, string expectedFallback)
    {
        Activity? previous = Activity.Current;
        Activity.Current = null;
        try
        {
            DefaultHttpContext ctx = new();
            ctx.TraceIdentifier = expectedFallback;
            ctx.Request.Headers["X-Trace-Id"] = supplied;

            Assert.Equal(expectedFallback, AgentProblemDetails.ResolveTraceId(ctx));
        }
        finally
        {
            Activity.Current = previous;
        }
    }

    [Fact]
    public void TraceKeyLengthBoundaries_64Accepted65Rejected()
    {
        Activity? previous = Activity.Current;
        Activity.Current = null;
        try
        {
            string valid64 = new('x', 64);
            DefaultHttpContext ok = new();
            ok.Request.Headers["X-Trace-Id"] = valid64;
            Assert.Equal(valid64, AgentProblemDetails.ResolveTraceId(ok));

            DefaultHttpContext tooLong = new();
            tooLong.TraceIdentifier = "fallback-ok";
            tooLong.Request.Headers["X-Trace-Id"] = new string('x', 65);
            Assert.Equal("fallback-ok", AgentProblemDetails.ResolveTraceId(tooLong));
        }
        finally
        {
            Activity.Current = previous;
        }
    }

    [Theory]
    [InlineData(401, "https://error.agent.com/providerunauthorized", "ProviderUnauthorized")]
    [InlineData(403, "https://error.agent.com/providerforbidden", "ProviderForbidden")]
    [InlineData(404, "https://error.agent.com/providernotfound", "ProviderNotFound")]
    [InlineData(429, "https://error.agent.com/providerratelimited", "ProviderRateLimited")]
    [InlineData(500, "https://error.agent.com/dependencyunavailable", "DependencyUnavailable")]
    public void Map_HttpRequestException_UsesExpectedSlugAndTitle(int statusCode, string expectedType, string expectedTitle)
    {
        var mapper = new AgentExceptionMapper(Microsoft.Extensions.Options.Options.Create(new AgentExceptionHandlingOptions()));

        var (status, pd) = mapper.Map(
            new HttpRequestException("provider detail", null, (HttpStatusCode)statusCode),
            "trace-x",
            "/api/v1/agent/chat");

        Assert.Equal(statusCode == 500 ? 503 : statusCode, status);
        Assert.Equal(expectedType, pd.Type);
        Assert.Equal(expectedTitle, pd.Title);
    }

    [Fact]
    public void Map_AgentAndAdmissionExceptions_PreserveTypeTitleAndExtensions()
    {
        var mapper = new AgentExceptionMapper(Microsoft.Extensions.Options.Options.Create(new AgentExceptionHandlingOptions()));

        var (status, agentPd) = mapper.Map(new AgentException(AgentErrorCode.RateLimited, "too many"), "tr");
        Assert.Equal(429, status);
        Assert.Equal("https://error.agent.com/rate-limited", agentPd.Type);
        Assert.Equal("RateLimited", agentPd.Title);
        Assert.Equal((int)AgentErrorCode.RateLimited, Assert.IsType<int>(agentPd.Extensions["errorCode"]));

        var (admStatus, admPd) = mapper.Map(new RuntimeAdmissionException(AgentErrorCode.RuntimeQueueFull, "full", 12), "tr");
        Assert.Equal(429, admStatus);
        Assert.Equal("https://error.agent.com/runtime-queue-full", admPd.Type);
        Assert.Equal(12, Assert.IsType<int>(admPd.Extensions["retryAfterSeconds"]));
    }
}
