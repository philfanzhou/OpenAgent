using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;

namespace OpenAgent.Engine.Hosting;

public static class ApplicationBuilderExtensions
{
    private const string DefaultHealthLivePath = "/health/live";
    private const string DefaultHealthReadyPath = "/health/ready";
    private const string HealthLiveTag = "live";
    private const string HealthReadyTag = "ready";

    public static IApplicationBuilder UseAgentHost(
        this IApplicationBuilder app,
        IConfiguration configuration,
        Action<AgentHostOptions>? configure = null)
    {
        var options = app.ApplicationServices.GetRequiredService<IOptions<AgentHostOptions>>().Value;

        if (options.EnableOpenTelemetry)
        {
            app.UseMiddleware<RequestTelemetryMiddleware>();
        }

        if (options.EnableCors)
        {
            app.UseCors(options.CorsPolicyName);
        }

        var env = app.ApplicationServices.GetRequiredService<IHostEnvironment>();
        if (options.EnableSwagger && env.IsDevelopment())
        {
            app.UseSwagger();
            app.UseSwaggerUI();
        }

        if (options.EnableJwtAuth)
            app.UseAuthentication();

        // 授权策略会解析租户和查询角色，异常同样需要映射为统一的 ProblemDetails。
        if (app.ApplicationServices.GetService<Errors.AgentExceptionMapper>() != null)
            app.UseAgentErrorHandling();

        if (options.EnableJwtAuth)
            app.UseAuthorization();

        if (options.EnableHealthChecks && app is IEndpointRouteBuilder endpoints)
        {
            MapHealthChecks(endpoints, options.HealthCheckLivePath, HealthLiveTag);
            MapHealthChecks(endpoints, options.HealthCheckReadyPath, HealthReadyTag);

            if (!string.Equals(options.HealthCheckLivePath, DefaultHealthLivePath, StringComparison.OrdinalIgnoreCase))
            {
                MapHealthChecks(endpoints, DefaultHealthLivePath, HealthLiveTag);
            }

            if (!string.Equals(options.HealthCheckReadyPath, DefaultHealthReadyPath, StringComparison.OrdinalIgnoreCase))
            {
                MapHealthChecks(endpoints, DefaultHealthReadyPath, HealthReadyTag);
            }

            endpoints.MapHealthReport();
        }

        if (options.EnableOpenTelemetry
            && app is IEndpointRouteBuilder metricsEndpoints
            && app.ApplicationServices.GetService<MeterProvider>() != null)
        {
            metricsEndpoints.MapPrometheusScrapingEndpoint("/metrics");
        }

        return app;
    }

    private static void MapHealthChecks(IEndpointRouteBuilder endpoints, string path, string tag)
    {
        endpoints.MapHealthChecks(path, new HealthCheckOptions
        {
            Predicate = r => r.Tags.Contains(tag)
        }).AllowAnonymous();
    }
}
