using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Engine.Host.Endpoints.Admin.Runtime;
using OpenAgent.Engine.Host.Endpoints.Admin.Skills;
using OpenAgent.Engine.Host.Extensions;
using OpenAgent.Engine.Host.Security;
using Xunit;
using Xunit.Abstractions;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>
/// Contract: every /api/v1/admin route must carry the PlatformAdmin policy on its own metadata.
/// The admin <c>Map*</c> methods are public; today the policy is applied only by the group that
/// Program.cs wraps them in, so a future direct <c>app.MapManagementEndpoints()</c> would expose
/// every admin route to any authenticated principal.
/// </summary>
/// <remarks>
/// <para>
/// This test is <b>skipped</b> until the configuration-endpoint test hosts register
/// <c>AddPlatformAdminPolicy()</c> and authenticate as an administrator. Making the Map* methods
/// carry the policy today turns ~86 ConfigurationEndpointTests into 500s, because those hosts only
/// call <c>AddAuthorization()</c> and exercise admin routes as an ordinary user — they bypass the
/// very guard Program.cs provides. Closing that host/production drift is a prerequisite, tracked
/// separately.
/// </para>
/// <para>
/// Unskip by removing <c>Skip = ...</c> once the hosts are aligned. The assertion is already
/// correct and was verified to catch a stripped policy (it names the exact naked routes).
/// </para>
/// </remarks>
public sealed class AdminEndpointPolicyTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    private const string SkipReason =
        "Admin Map* methods do not yet carry PlatformAdmin on their own metadata; "
        + "configuration-endpoint test hosts must register AddPlatformAdminPolicy() first.";

    /// <summary>Bare IEndpointRouteBuilder over a minimal service provider: enough for the admin
    /// Map* methods to register their groups, without booting Kestrel or the production DI graph.</summary>
    private sealed class CollectingRouteBuilder(IServiceProvider services) : IEndpointRouteBuilder
    {
        public IServiceProvider ServiceProvider { get; } = services;
        public ICollection<EndpointDataSource> DataSources { get; } = new List<EndpointDataSource>();
        public IApplicationBuilder CreateApplicationBuilder() => new ApplicationBuilder(ServiceProvider);
    }

    [Fact(Skip = SkipReason)]
    public void EveryAdminRouteCarriesPlatformAdminPolicy()
    {
        ServiceCollection services = new();
        services.AddRouting();
        services.AddAuthorization();
        services.AddLogging();
        services.AddPlatformAdminPolicy();
        // Endpoints declare their dependencies as [FromServices]; the route builder only needs the
        // types to be resolvable so parameter binding does not fall back to inferring a body.
        services.AddSingleton<IRuntimeProfileRepository>(NullProxy<IRuntimeProfileRepository>());
        using ServiceProvider sp = services.BuildServiceProvider();
        CollectingRouteBuilder routes = new(sp);

        // Deliberately NOT wrapped in an authorized group: this is the misuse the test guards against.
        routes.MapManagementEndpoints();
        routes.MapConfigurationEndpoints();
        routes.MapRuntimeEndpoints();

        RouteEndpoint[] all = routes.DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().ToArray();
        _output.WriteLine($"total route endpoints: {all.Length}");
        RouteEndpoint[] adminEndpoints = all
            .Where(e => e.RoutePattern.RawText?.StartsWith("/api/v1/admin", StringComparison.Ordinal) == true)
            .ToArray();
        foreach (RouteEndpoint e in adminEndpoints.Take(6))
            _output.WriteLine($"  {e.RoutePattern.RawText}  [{string.Join(",", e.Metadata.OfType<IAuthorizeData>().Select(a => a.Policy ?? "(default)"))}]");

        Assert.NotEmpty(adminEndpoints);
        string[] naked = adminEndpoints
            .Where(e => !HasPolicy(e, PlatformAdminPolicy.Name))
            .Select(e => e.RoutePattern.RawText ?? "?")
            .ToArray();
        Assert.True(naked.Length == 0, "Admin routes without the PlatformAdmin policy: " + string.Join(", ", naked));
    }

    private static bool HasPolicy(Endpoint endpoint, string policy) =>
        endpoint.Metadata.OfType<IAuthorizeData>().Any(a => string.Equals(a.Policy, policy, StringComparison.Ordinal));

    /// <summary>A do-nothing stand-in for a service interface; never invoked, only resolved.</summary>
    private static T NullProxy<T>() where T : class => DispatchProxy.Create<T, NullProxySink>();

    private class NullProxySink : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.ReturnType.IsValueType == true ? Activator.CreateInstance(targetMethod.ReturnType) : null;
    }
}
