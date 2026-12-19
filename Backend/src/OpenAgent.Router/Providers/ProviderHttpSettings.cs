using OpenAgent.Engine.Hosting;

namespace OpenAgent.Router.Providers;

internal static class ProviderHttpSettings
{
    internal static string ReadPath(IConfiguration settings, string key, string fallback)
    {
        string? value = settings[key];
        string path = string.IsNullOrWhiteSpace(value) ? fallback : value;
        return path.StartsWith('/') ? path : $"/{path}";
    }

    internal static string? ReadBaseUrl(IConfiguration settings)
    {
        string? value = settings["BaseUrl"];
        return string.IsNullOrWhiteSpace(value) ? null : value.TrimEnd('/');
    }

    internal static IReadOnlyDictionary<string, string> ReadServiceHeaders(IConfiguration settings) =>
        settings.GetSection("ServiceHeaders")
            .GetChildren()
            .Where(header => header.Value != null)
            .ToDictionary(header => header.Key, header => header.Value!, StringComparer.OrdinalIgnoreCase);

    internal static SocketsHttpHandler CreateHandler(IConfiguration settings, bool allowInsecureTls) =>
        HttpClientSecurity.CreateSocketsHttpHandler(settings, TimeSpan.FromSeconds(15), allowInsecureTls);
}
