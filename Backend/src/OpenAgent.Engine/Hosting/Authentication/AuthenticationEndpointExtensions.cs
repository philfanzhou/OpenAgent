using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Authentication;
using OpenAgent.Contracts.Responses;
using OpenAgent.Engine.Hosting.Errors;
using OpenAgent.Engine.Hosting.Security;

namespace OpenAgent.Engine.Hosting.Authentication;

public static class AuthenticationEndpointExtensions
{
    public static IEndpointRouteBuilder MapAgentAuthenticationEndpoints(
        this IEndpointRouteBuilder endpoints)
    {
        IHostEnvironment environment = endpoints.ServiceProvider.GetRequiredService<IHostEnvironment>();
        AgentAuthenticationOptions options = endpoints.ServiceProvider
            .GetRequiredService<IOptions<AgentAuthenticationOptions>>().Value;
        RouteGroupBuilder group = endpoints.MapGroup("/api/v1/auth");

        group.MapGet("/config", () => TypedResults.Ok(new AuthConfigResponse
        {
            Mode = options.Mode.ToString(),
            Keycloak = new KeycloakConfigResponse
            {
                Enabled = options.Mode == AgentAuthenticationMode.JwtBearer && options.EnableKeycloak
            },
            Password = new PasswordAuthConfigResponse
            {
                Enabled = options.Mode == AgentAuthenticationMode.Basic,
                Endpoint = "/api/v1/auth/password/token"
            },
            Anonymous = new AnonymousAuthConfigResponse
            {
                Enabled = environment.IsDevelopment()
                    && options.Mode == AgentAuthenticationMode.Basic
                    && options.AllowDevelopmentAnonymous
            },
            Oidc = options.Mode == AgentAuthenticationMode.JwtBearer
                ? new OidcConfigResponse
                {
                    Authority = options.Authority,
                    ClientId = options.ClientId,
                    Audience = options.Audience,
                    Scopes = options.Scopes.Length == 0 ? ["openid", "profile"] : options.Scopes
                }
                : null
        }))
            .AllowAnonymous()
            .WithName("GetAuthConfig")
            .WithTags("Authentication");

        if (options.Mode == AgentAuthenticationMode.Basic)
        {
            group.MapPost("/password/token",
                Results<Ok<TokenResponse>, ProblemHttpResult> (PasswordLoginRequest request, HttpContext context) =>
            {
                if (string.IsNullOrWhiteSpace(request.Username)
                    || string.IsNullOrWhiteSpace(request.Password))
                {
                    return TypedResults.Problem(AgentProblemDetails.Invalid(
                        "username_and_password_required", context));
                }

                // Shared singleton with the Basic authentication handler so
                // every failed attempt counts toward the lockout.
                ILoginThrottle? throttle = context.RequestServices.GetService<ILoginThrottle>();
                if (throttle is not null
                    && throttle.IsLockedOut(request.Username, out TimeSpan retryAfter))
                {
                    SetRetryAfterHeader(context, retryAfter);
                    return TypedResults.Problem(AgentProblemDetails.AuthenticationRequired(
                        LockedOutMessage(retryAfter), context));
                }

                if (!BasicCredentials.IsValid(request.Username, request.Password, options))
                {
                    throttle?.RecordFailure(request.Username);
                    return TypedResults.Problem(AgentProblemDetails.AuthenticationRequired(
                        "Invalid username or password.", context));
                }

                throttle?.RecordSuccess(request.Username);

                string basicCredential = Convert.ToBase64String(
                    Encoding.UTF8.GetBytes($"{request.Username}:{request.Password}"));
                return TypedResults.Ok(new TokenResponse
                {
                    AccessToken = basicCredential,
                    TokenType = BasicAuthenticationHandler.SchemeName
                });
            })
                .AllowAnonymous()
                .WithName("IssuePasswordToken")
                .WithTags("Authentication");
        }

        return endpoints;
    }

    internal static void SetRetryAfterHeader(HttpContext context, TimeSpan retryAfter)
    {
        int seconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
        context.Response.Headers["Retry-After"] = seconds.ToString();
    }

    internal static string LockedOutMessage(TimeSpan retryAfter) =>
        $"Account temporarily locked due to repeated login failures. Retry after "
        + $"{Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds))} seconds.";
}
