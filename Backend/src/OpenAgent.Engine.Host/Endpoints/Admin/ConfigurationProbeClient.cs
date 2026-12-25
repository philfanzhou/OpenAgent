using System.Net.Http.Headers;

namespace OpenAgent.Engine.Host.Endpoints.Admin;

internal static class ConfigurationProbeClient
{
    // Preserve the existing HttpClient log categories for deployments filtering by name.
    internal const string Name = "AgentLogin";

    internal static IHttpClientBuilder AddConfigurationProbeClient(this IServiceCollection services) =>
        services.AddHttpClient(Name, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        });
}
