using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using System.IdentityModel.Tokens.Jwt;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenAgent.Engine.Hosting.Security;

namespace OpenAgent.Engine.Hosting.Authentication;

internal static class AgentAuthenticationExtensions
{
    internal static IServiceCollection AddAgentAuthentication(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        AgentAuthenticationOptions options = configuration
            .GetSection("Authentication")
            .Get<AgentAuthenticationOptions>() ?? new AgentAuthenticationOptions();
        var boundary = configuration.GetSection("AgentAccess").Get<AgentAccessPolicy>() ?? new();
        services.AddSingleton(boundary);
        services.AddSingleton<OpenAgent.Contracts.Security.IAgentAccessBoundary>(boundary);
        services.AddOptions<AgentAuthenticationOptions>()
            .Validate(
                value => value.Mode != AgentAuthenticationMode.JwtBearer
                    || (!string.IsNullOrWhiteSpace(value.Authority)
                        && !string.IsNullOrWhiteSpace(value.Audience)),
                "JWT Bearer authentication requires Authority and Audience.")
            .PostConfigure<ILoggerFactory>((value, logging) =>
            {
                if (value.Mode == AgentAuthenticationMode.JwtBearer && !string.IsNullOrWhiteSpace(boundary.DirectTenant)
                    && string.IsNullOrWhiteSpace(value.ClientId))
                    logging.CreateLogger(nameof(AgentAuthenticationExtensions))
                        .LogWarning("Direct tenant JWT requests will be denied until Authentication:ClientId is configured.");
            })
            .Validate(
                value => value.ClockSkewSeconds is >= 0 and <= 300,
                "Authentication ClockSkewSeconds must be between 0 and 300.")
            .Validate(
                value => value.LoginMaxFailures is >= 1 and <= 100,
                "Authentication LoginMaxFailures must be between 1 and 100.")
            .Validate(
                value => value.LoginLockoutSeconds is >= 1 and <= 86400,
                "Authentication LoginLockoutSeconds must be between 1 and 86400.")
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<AgentAuthenticationOptions>>(provider =>
            new AgentAuthenticationOptionsValidator(provider.GetService<IHostEnvironment>()));
        string primaryScheme = options.Mode == AgentAuthenticationMode.Basic
            ? BasicAuthenticationHandler.SchemeName
            : JwtBearerDefaults.AuthenticationScheme;
        string defaultScheme = options.EnableApiKey ? "Agent" : primaryScheme;
        AuthenticationBuilder authentication = services.AddAuthentication(defaultScheme);
        if (options.Mode == AgentAuthenticationMode.Basic)
        {
            services.TryAddSingleton<ILoginThrottle>(new MemoryLoginThrottle(options));
            authentication
                .AddScheme<AuthenticationSchemeOptions, BasicAuthenticationHandler>(
                    BasicAuthenticationHandler.SchemeName, _ => { });
        }
        else
        {
            authentication
                .AddJwtBearer(jwt =>
                {
                    jwt.Authority = options.Authority;
                    if (!string.IsNullOrWhiteSpace(options.MetadataAddress))
                    {
                        jwt.MetadataAddress = options.MetadataAddress;
                    }
                    jwt.Audience = options.Audience;
                    jwt.RequireHttpsMetadata = options.RequireHttpsMetadata;
                    jwt.BackchannelHttpHandler = HttpClientSecurity.CreateHttpClientHandler(configuration);
                    jwt.MapInboundClaims = false;
                    jwt.SaveToken = false;
                    jwt.Events.OnTokenValidated = context =>
                    {
                        // Keep identity and profile fields. Business grants come only from OpenAgent.
                        if (context.Principal?.Identity is System.Security.Claims.ClaimsIdentity identity)
                        {
                            // Only user tokens may enter workspace registration (including first-admin setup).
                            if (identity.Claims.Any(c => c.Type switch
                            {
                                "gty" or "grant_type" => c.Value is "client_credentials" or "client-credentials",
                                "idtyp" => c.Value == "app",
                                _ => false
                            }))
                            {
                                context.Fail("Application credentials must use the platform API key scheme.");
                                return Task.CompletedTask;
                            }

                            // 独立委托受众的角色和范围由 AgentAccessMiddleware 验证并重建。
                            if (boundary.IsDelegated(context.Principal)) return Task.CompletedTask;

                            foreach (var claim in identity.Claims.Where(c => c.Type is
                                "role" or "roles" or "group" or "groups" or "permissions" or "scope" or "scp"
                                or System.Security.Claims.ClaimTypes.Role).ToArray())
                                identity.RemoveClaim(claim);
                        }
                        return Task.CompletedTask;
                    };
                    jwt.TokenValidationParameters = new TokenValidationParameters
                    {
                        AuthenticationType = JwtBearerDefaults.AuthenticationScheme,
                        NameClaimType = "name",

                        ValidateIssuer = true,
                        ValidateAudience = true,
                        IgnoreTrailingSlashWhenValidatingAudience = !boundary.Enabled,
                        ValidAudiences = boundary.Enabled
                            ? [options.Audience!, boundary.Audience]
                            : null,
                        ValidateLifetime = true,
                        ValidateIssuerSigningKey = true,
                        ClockSkew = TimeSpan.FromSeconds(options.ClockSkewSeconds)
                    };
                });
        }

        if (options.EnableApiKey)
        {
            authentication
                .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(
                    ApiKeyAuthenticationHandler.SchemeName, _ => { });
            authentication.AddPolicyScheme("Agent", null, policy =>
            {
                policy.ForwardDefaultSelector = context =>
                {
                    string? authorization = context.Request.Headers.Authorization.FirstOrDefault();
                    if (authorization?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true)
                    {
                        string token = authorization["Bearer ".Length..].Trim();
                        return options.Mode == AgentAuthenticationMode.JwtBearer
                            && new JwtSecurityTokenHandler().CanReadToken(token)
                            ? JwtBearerDefaults.AuthenticationScheme
                            : ApiKeyAuthenticationHandler.SchemeName;
                    }

                    return primaryScheme;
                };
            });
        }

        services.AddAuthorization(authorization =>
        {
            AuthorizationPolicy defaultPolicy = new AuthorizationPolicyBuilder(defaultScheme)
                .RequireAuthenticatedUser()
                .Build();
            authorization.DefaultPolicy = defaultPolicy;
        });

        return services;
    }
}
