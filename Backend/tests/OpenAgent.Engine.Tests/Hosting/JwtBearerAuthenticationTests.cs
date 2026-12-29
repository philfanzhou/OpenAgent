using OpenAgent.Engine.Hosting;
using OpenAgent.Engine.Host.Security;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Contracts.Security;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public class JwtBearerAuthenticationTests
{
    [Theory]
    [InlineData("Basic", "true", "tenant-1", true)]
    [InlineData("Basic", "true", "tenant-2", false)]
    [InlineData("Basic", "false", "tenant-1", false)]
    [InlineData("Bearer", "true", "tenant-1", false)]
    [InlineData("ApiKey", "true", "tenant-1", false)]
    public void ManagementIdentity_OnlyMapsVerifiedBasicInMatchingTenant(
        string scheme, string verified, string tenant, bool expected)
    {
        var identity = new ClaimsIdentity([new Claim("tenant_id", "tenant-1"), new Claim("sub", "dev"),
            new Claim("basic_verified", verified), new Claim(ClaimTypes.Role, "Admin")], scheme);
        var user = new AgentUserContext { UserId = "dev", TenantId = tenant };
        Assert.Equal(expected ? new SsoIdentity("urn:openagent:basic", "dev") : null,
            RoleAccessIdentity.ReadBasic(new ClaimsPrincipal(identity), user.UserId, user.TenantId));
    }

    private const string Issuer = "https://identity.example";
    private const string Audience = "openagent-api";
    private static readonly SymmetricSecurityKey SigningKey = new(
        Encoding.UTF8.GetBytes("openagent-test-signing-key-at-least-32-bytes"));

    [Fact]
    public async Task AuthenticateAsync_VerifiedToken_ReturnsClaimsIdentity()
    {
        using ServiceProvider provider = CreateProvider();
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Headers.Authorization = $"Bearer {CreateToken(DateTime.UtcNow.AddMinutes(5))}";

        AuthenticateResult result = await context.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);

        Assert.True(result.Succeeded);
        Assert.Equal("user-1", result.Principal?.FindFirst("sub")?.Value);
        Assert.Equal("tenant-1", result.Principal?.FindFirst("tid")?.Value);
    }

    [Fact]
    public async Task AuthenticateAsync_TokenWithoutRoles_ProvidesSsoIdentityForRegistration()
    {
        using ServiceProvider provider = CreateProvider();
        AgentUserContext user = await AuthenticateRoleUserAsync(provider, new Claim("scope", "openid"));

        Assert.True(user.IsAuthenticated);
        Assert.Equal("tenant-1", user.TenantId);
        Assert.Empty(user.Roles);
        Assert.Equal(new SsoIdentity(Issuer, "user-1"), user.SsoIdentity);
    }

    [Theory]
    [InlineData("alice", "alias", "Alice Smith", "alice", "alice")]
    [InlineData(" ", "alias", "Alice Smith", "alias", "alias")]
    [InlineData("", "", "Alice Smith", "", "Alice Smith")]
    [InlineData("", "", " ", "", null)]
    public async Task Registration_SeparatesLoginFromProfileName(
        string preferred, string username, string name, string login, string? display)
    {
        using ServiceProvider provider = CreateProvider();
        Claim[] claims = [new("preferred_username", preferred), new("username", username), new("name", name)];
        ClaimsPrincipal principal = await AuthenticatePrincipalAsync(provider, claims);
        var user = await AuthenticateRoleUserAsync(provider, claims);

        Assert.Equal(login, RoleAccessIdentity.LoginName(principal, user.SsoIdentity!));
        Assert.Equal(display, user.Username);
        Assert.Equal("user-1", user.UserId);
    }

    [Fact]
    public async Task BearerGrantsAreDiscardedAndOnlyAssignedPlatformRoleReachesExecution()
    {
        using ServiceProvider provider = CreateProvider();
        ClaimsPrincipal principal = await AuthenticatePrincipalAsync(provider,
        [
            new Claim("roles", "Admin"), new Claim("group", "owners"), new Claim("scope", "agent.admin"),
            new Claim("permissions", "tool.invoke"), new Claim("preferred_username", "alice")
        ]);
        Assert.DoesNotContain(principal.Claims, c => c.Type is "roles" or "group" or "scope" or "permissions");
        var context = new DefaultHttpContext { User = principal };
        context.Request.Path = "/api/v1/agent/chat";
        context.Request.Method = "POST";
        var roles = new Moq.Mock<IRoleAccessStore>(Moq.MockBehavior.Strict);
        roles.Setup(r => r.GetAssignedRoleAsync("tenant-1", new SsoIdentity(Issuer, "user-1"), default))
            .Returns(Task.FromResult<AccessRole?>(new AccessRole(Guid.NewGuid(), "Sales")));
        AgentUserContextMiddleware middleware = new(
            _ => Task.CompletedTask, NullLogger<AgentUserContextMiddleware>.Instance, roles.Object);
        await middleware.InvokeAsync(context);
        var user = context.GetAgentRequest().User;
        Assert.Equal("alice", user.Username);
        Assert.Equal("Sales", Assert.Single(user.Roles));
        Assert.Empty(user.Groups);
        Assert.False(user.Claims.ContainsKey("scope"));
    }

    [Fact]
    public void RoleAccessIdentity_ApiKeyWithSsoClaims_IsNotAnSsoIdentity()
    {
        ClaimsPrincipal principal = new(new ClaimsIdentity(
            [new Claim("iss", Issuer), new Claim("sub", "user-1"), new Claim("roles", "Admin")], "ApiKey"));

        Assert.Null(RoleAccessIdentity.Read(principal));
    }

    [Theory]
    [InlineData("true", "user@example.com", "user@example.com")]
    [InlineData("True", "user@example.com", "user@example.com")]
    [InlineData("false", "user@example.com", null)]
    [InlineData(null, "user@example.com", null)]
    [InlineData("true", null, null)]
    public async Task VerifiedEmail_BearerToken_ReturnsOnlyAProviderVerifiedEmail(
        string? verified, string? email, string? expected)
    {
        using ServiceProvider provider = CreateProvider();
        List<Claim> claims = [];
        if (verified is not null)
        {
            claims.Add(new Claim("email_verified", verified));
        }
        if (email is not null)
        {
            claims.Add(new Claim("email", email));
        }

        ClaimsPrincipal principal = await AuthenticatePrincipalAsync(provider, [.. claims]);

        Assert.Equal(expected, RoleAccessIdentity.VerifiedEmail(principal));
    }

    [Theory]
    [InlineData("email", "other@example.com")]
    [InlineData("email_verified", "false")]
    public void VerifiedEmail_AmbiguousClaimsDoNotVerifyAnAddress(string type, string value)
    {
        ClaimsPrincipal user = new(new ClaimsIdentity(
            [new Claim("email", "staff@example.com"), new Claim("email_verified", "true"),
             new Claim(type, value)], "Bearer"));
        Assert.Null(RoleAccessIdentity.VerifiedEmail(user));
    }

    [Fact]
    public async Task VerifiedEmail_EmailLongerThanItsColumn_IsIgnored()
    {
        using ServiceProvider provider = CreateProvider();

        ClaimsPrincipal principal = await AuthenticatePrincipalAsync(provider,
        [
            new Claim("email_verified", "true"),
            new Claim("email", new string('a', 257))
        ]);

        Assert.Null(RoleAccessIdentity.VerifiedEmail(principal));
    }

    [Fact]
    public void VerifiedEmail_EmailClaimOfAnotherScheme_IsIgnored()
    {
        ClaimsPrincipal principal = new(new ClaimsIdentity(
            [new Claim("email", "user@example.com"), new Claim("email_verified", "true")], "ApiKey"));

        Assert.Null(RoleAccessIdentity.VerifiedEmail(principal));
    }

    [Theory]
    [InlineData("gty", "client-credentials")]
    [InlineData("grant_type", "client_credentials")]
    [InlineData("idtyp", "app")]
    public async Task MachineTokenCannotStartAWorkspaceSession(string type, string value)
    {
        using ServiceProvider provider = CreateProvider();
        var context = new DefaultHttpContext { RequestServices = provider };
        string token = CreateToken(DateTime.UtcNow.AddMinutes(5), new Claim(type, value), new Claim("roles", "Admin"));
        context.Request.Headers.Authorization = $"Bearer {token}";
        var result = await context.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task AuthenticateAsync_ExpiredToken_IsRejected()
    {
        using ServiceProvider provider = CreateProvider();
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Headers.Authorization = $"Bearer {CreateToken(DateTime.UtcNow.AddMinutes(-1))}";

        AuthenticateResult result = await context.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);

        Assert.False(result.Succeeded);
        Assert.IsType<SecurityTokenExpiredException>(result.Failure);
    }

    private static async Task<ClaimsPrincipal> AuthenticatePrincipalAsync(ServiceProvider provider, Claim[] claims)
    {
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Headers.Authorization = $"Bearer {CreateToken(DateTime.UtcNow.AddMinutes(5), claims)}";

        AuthenticateResult result = await context.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);

        Assert.True(result.Succeeded);
        return Assert.IsType<ClaimsPrincipal>(result.Principal);
    }

    private static async Task<AgentUserContext> AuthenticateRoleUserAsync(
        ServiceProvider provider, params Claim[] claims)
    {
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Headers.Authorization = $"Bearer {CreateToken(DateTime.UtcNow.AddMinutes(5), claims)}";
        AuthenticateResult result = await context.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
        context.User = Assert.IsType<ClaimsPrincipal>(result.Principal);
        context.Request.Path = "/api/v1/agent/me";
        AgentUserContextMiddleware middleware = new(
            _ => Task.CompletedTask, NullLogger<AgentUserContextMiddleware>.Instance);
        await middleware.InvokeAsync(context);

        return Assert.IsType<AgentUserContext>(context.GetAgentRequest().User);
    }

    private static ServiceProvider CreateProvider()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Authentication:Mode"] = "JwtBearer",
                ["Authentication:Authority"] = Issuer,
                ["Authentication:Audience"] = Audience,
                ["Authentication:ClockSkewSeconds"] = "0"
            }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAgentHost(configuration, options =>
        {
            options.EnableCors = false;
            options.EnableSwagger = false;
            options.EnableHealthChecks = false;
            options.EnableOpenTelemetry = false;
        });
        // Supply local metadata before JwtBearer creates its discovery manager.
        services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
        {
            options.Configuration = new OpenIdConnectConfiguration { Issuer = Issuer };
            options.Configuration.SigningKeys.Add(SigningKey);
            options.TokenValidationParameters.ValidIssuer = Issuer;
            options.TokenValidationParameters.ValidAudience = Audience;
            options.TokenValidationParameters.IssuerSigningKey = SigningKey;
        });
        return services.BuildServiceProvider();
    }

    private static string CreateToken(DateTime expires, params Claim[] additionalClaims)
    {
        var token = new JwtSecurityToken(
            issuer: Issuer,
            audience: Audience,
            claims:
            [
                new Claim("sub", "user-1"),
                new Claim("tid", "tenant-1"),
                .. additionalClaims
            ],
            notBefore: DateTime.UtcNow.AddMinutes(-10),
            expires: expires,
            signingCredentials: new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
