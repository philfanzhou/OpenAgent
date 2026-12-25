using System.Net.Http.Headers;
using OpenAgent.Engine.Hosting;

namespace OpenAgent.Engine.Host.Endpoints.Admin;

internal static class ConfigurationProbeClient
{
    // Preserve the existing HttpClient log categories for deployments filtering by name.
    internal const string Name = "AgentLogin";
    internal const string Images = "ImageModelProbe";

    internal static IHttpClientBuilder AddConfigurationProbeClient(this IServiceCollection services)
    {
        services.AddHttpClient(Images, Configure).ConfigurePrimaryHttpMessageHandler(provider =>
        {
            var handler = HttpClientSecurity.CreateHttpClientHandler(
                provider.GetRequiredService<IConfiguration>(), allowAutoRedirect: false);
            handler.UseCookies = false;
            return handler;
        });
        return services.AddHttpClient(Name, Configure);
    }

    private static void Configure(HttpClient client)
    {
        client.Timeout = TimeSpan.FromSeconds(30);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }
}
