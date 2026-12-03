using OpenAgent.Engine.Hosting;
using OpenAgent.Engine.Host.Security;
using OpenAgent.Engine.Host.Extensions;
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
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public class JwtBearerAuthenticationTests
{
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

    [Theory]
    [InlineData("tenant-1", Issuer, "user-1", true)]
    [InlineData("tenant-2", Issuer, "user-1", false)]
    [InlineData("tenant-1", "https://other-issuer.example", "user-1", false)]
    [InlineData("tenant-1", Issuer, "User-1", false)]
    public async Task AuthenticateAsync_BootstrapAdmin_RequiresExactSsoIdentity(
        string tenant, string issuer, string subject, bool canManage)
    {
        using ServiceProvider provider = CreateProvider(new Dictionary<string, string?>
        {
            ["RoleAccess:BootstrapAdmins:0:TenantId"] = tenant,
            ["RoleAccess:BootstrapAdmins:0:Issuer"] = issuer,
            ["RoleAccess:BootstrapAdmins:0:Subject"] = subject
        });
        AgentUserContext user = await AuthenticateRoleUserAsync(provider);
        Assert.Empty(user.Roles);
        Assert.Equal(new SsoIdentity(Issuer, "user-1"), user.SsoIdentity);

        Assert.Equal(canManage, provider.GetRequiredService<IOptions<RoleAccessOptions>>().Value.CanManage(user));
    }

    [Fact]
    public async Task AuthenticateAsync_NoBootstrapAdmin_IgnoresSsoRolesAndScopes()
    {
        using ServiceProvider provider = CreateProvider();
        AgentUserContext user = await AuthenticateRoleUserAsync(provider,
            new Claim("roles", "Admin"), new Claim("scope", "openid agent.roles.manage"));

        Assert.Contains("Admin", user.Roles);
        Assert.False(provider.GetRequiredService<IOptions<RoleAccessOptions>>().Value.CanManage(user));
    }

    [Fact]
    public void RoleAccessOptions_IncompleteBootstrapAdmin_FailsValidation()
    {
        using ServiceProvider provider = CreateProvider(new Dictionary<string, string?>
        {
            ["RoleAccess:BootstrapAdmins:0:TenantId"] = "tenant-1",
            ["RoleAccess:BootstrapAdmins:0:Issuer"] = Issuer
        });

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<RoleAccessOptions>>().Value);
    }

    [Fact]
    public void RoleAccessIdentity_ApiKeyWithSsoClaims_IsNotAnSsoIdentity()
    {
        ClaimsPrincipal principal = new(new ClaimsIdentity(
            [new Claim("iss", Issuer), new Claim("sub", "user-1"), new Claim("roles", "Admin")], "ApiKey"));

        Assert.Null(RoleAccessIdentity.Read(principal));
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

    private static ServiceProvider CreateProvider(Dictionary<string, string?>? settings = null)
    {
        IConfigurationBuilder configurationBuilder = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Authentication:Mode"] = "JwtBearer",
                ["Authentication:Authority"] = Issuer,
                ["Authentication:Audience"] = Audience,
                ["Authentication:ClientId"] = "openagent-chat",
                ["Authentication:ClockSkewSeconds"] = "0"
            });
        if (settings is not null)
        {
            configurationBuilder.AddInMemoryCollection(settings);
        }
        IConfiguration configuration = configurationBuilder.Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRoleAccessAdministration(configuration);
        services.AddAgentHost(configuration, options =>
        {
            options.EnableCors = false;
            options.EnableSwagger = false;
            options.EnableHealthChecks = false;
            options.EnableOpenTelemetry = false;
        });
        services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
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
