using System.Diagnostics;
using System.Text;
using OpenAgent.Engine.Hosting;

namespace OpenAgent.Router.Endpoints;

internal static class ForwardingContextBuilder
{
    private static readonly string[] ForwardContextHeaders =
        ["traceparent", "tracestate", "baggage", "Correlation-Context"];

    internal static HttpMessageInvoker CreateClient(IConfiguration configuration)
    {
        SocketsHttpHandler handler = HttpClientSecurity.CreateSocketsHttpHandler(configuration, TimeSpan.FromSeconds(15));
        handler.ActivityHeadersPropagator = null;
        return new HttpMessageInvoker(handler);
    }

    internal static ValueTask ApplyAsync(
        HttpRequestMessage proxyRequest,
        Uri targetUri,
        string traceId,
        bool propagateBaggage = true)
    {
        proxyRequest.RequestUri = targetUri;
        proxyRequest.Headers.Remove("X-Trace-Id");
        proxyRequest.Headers.TryAddWithoutValidation("X-Trace-Id", traceId);
        foreach (string header in ForwardContextHeaders)
            proxyRequest.Headers.Remove(header);
        if (Activity.Current is { IdFormat: ActivityIdFormat.W3C, Id: { } traceParent } activity)
        {
            proxyRequest.Headers.TryAddWithoutValidation("traceparent", traceParent);
            if (!string.IsNullOrEmpty(activity.TraceStateString))
                proxyRequest.Headers.TryAddWithoutValidation("tracestate", activity.TraceStateString);
            if (propagateBaggage)
            {
                StringBuilder? baggage = null;
                foreach (KeyValuePair<string, string?> item in activity.Baggage)
                {
                    baggage ??= new StringBuilder();
                    if (baggage.Length > 0)
                    {
                        baggage.Append(',');
                    }

                    baggage.Append(Uri.EscapeDataString(item.Key))
                        .Append('=')
                        .Append(Uri.EscapeDataString(item.Value ?? string.Empty));
                }

                if (baggage is { Length: > 0 and <= 8192 })
                {
                    proxyRequest.Headers.TryAddWithoutValidation("baggage", baggage.ToString());
                }
            }
        }
        return ValueTask.CompletedTask;
    }
}
