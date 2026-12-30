using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using OpenAgent.Contracts.Security;
using OpenAgent.Router.Security;
using Xunit;

namespace OpenAgent.Router.Tests.Security;

public class JwtUserContextMiddlewareTests
{
    [Fact]
    public async Task InvokeAsync_HeaderWithoutTenantClaim_ThrowsTenantNotFound()
    {
        bool called = false;
        JwtUserContextMiddleware middleware = CreateMiddleware(
            _ =>
            {
                called = true;
                return Task.CompletedTask;
            });
        DefaultHttpContext context = CreateContext();
        context.Request.Headers["X-Tenant-Id"] = "spoofed-tenant";

        // 缺租户声明时抛领域异常，由共享全局异常中间件统一转换为 ProblemDetails 400。
        var exception = await Assert.ThrowsAsync<AgentException>(
            () => middleware.InvokeAsync(context));

        Assert.Equal(OpenAgent.Contracts.Requests.AgentErrorCode.TenantNotFound, exception.ErrorCode);
        Assert.False(called);
    }

    [Fact]
    public async Task InvokeAsync_TenantClaimAndHeaderMismatch_DoesNotStopForwarding()
    {
        bool called = false;
        JwtUserContextMiddleware middleware = CreateMiddleware(
            _ =>
            {
                called = true;
                return Task.CompletedTask;
            });
        DefaultHttpContext context = CreateContext("trusted-tenant");
        context.Request.Headers["X-Tenant-Id"] = "spoofed-tenant";

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.True(called);
    }

    [Fact]
    public async Task InvokeAsync_AuthenticatedClaims_PopulatesIdentityProfile()
    {
        JwtUserContextMiddleware middleware = CreateMiddleware(
            _ => Task.CompletedTask);
        DefaultHttpContext context = CreateContext("trusted-tenant");
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", "keycloak-user-id"),
            new Claim("preferred_username", "alice"),
            new Claim("email", "alice@example.com"),
            new Claim("tenant_id", "trusted-tenant")
        ], "Test"));

        await middleware.InvokeAsync(context);

        AgentUserContext user = Assert.IsType<AgentUserContext>(context.Features.Get<IAgentUserContext>());
        Assert.Equal("keycloak-user-id", user.UserId);
        Assert.Equal("alice", user.Username);
        Assert.Equal("alice@example.com", user.Email);
    }

    [Fact]
    public async Task InvokeAsync_AudienceClaims_ReadsAllIdentitiesCaseInsensitivelyWithoutDeduplicating()
    {
        var first = new ClaimsIdentity(
            [
                new Claim("sub", "u1"),
                new Claim("tenant_id", "trusted-tenant"),
                new Claim("aud", "a1")
            ],
            "Bearer");
        var second = new ClaimsIdentity(
        [
            new Claim("AUD", "A1"),
            new Claim("aud", "a2")
        ], "Bearer");
        DefaultHttpContext context = CreateContext();
        context.User = new ClaimsPrincipal([first, second]);

        await CreateMiddleware(_ => Task.CompletedTask).InvokeAsync(context);

        AgentUserContext user = Assert.IsType<AgentUserContext>(context.Features.Get<IAgentUserContext>());
        Assert.Equal(["a1", "A1", "a2"], user.Audience);
        Assert.Equal("u1", user.UserId);
    }

    private static JwtUserContextMiddleware CreateMiddleware(RequestDelegate next)
    {
        return new JwtUserContextMiddleware(
            next,
            NullLogger<JwtUserContextMiddleware>.Instance);
    }

    private static DefaultHttpContext CreateContext(string? tenantId = null)
    {
        var claims = new List<Claim> { new("sub", "user-1") };
        if (tenantId != null)
        {
            claims.Add(new Claim("tenant_id", tenantId));
        }

        var context = new DefaultHttpContext();
        context.Request.Path = "/api/v1/agent/chat";
        context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
        return context;
    }
}
