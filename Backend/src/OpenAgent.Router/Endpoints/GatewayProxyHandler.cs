using System.Text.Json;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Hosting.Errors;
using OpenAgent.Router.Observability;
using StackExchange.Redis;
using Yarp.ReverseProxy.Forwarder;

namespace OpenAgent.Router.Endpoints;

internal static class GatewayProxyHandler
{
    internal static async Task<IResult> HandleAsync(
        HttpContext context,
        IHttpForwarder forwarder,
        IAgentUserContext userContext,
        IRouteTable routeTable,
        ILogger logger,
        HttpMessageInvoker httpClient,
        ForwarderRequestConfig requestConfig,
        string? conversationQueryPath = null,
        bool requireAuthentication = true)
    {
        if (requireAuthentication && (userContext == null || !userContext.IsAuthenticated))
        {
            return TypedResults.Problem(AgentProblemDetails.AuthenticationRequired(
                "Authentication is required.", context));
        }

        string? tenantId = userContext.IsAuthenticated ? userContext.TenantId : null;
        string? headerId = context.Request.Headers["X-Conversation-Id"].FirstOrDefault();
        // StopTask binds conversationId from the query. Route to the same run even with a stale UI header.
        string? taskConversation = context.Request.RouteValues.ContainsKey("turnId")
            ? context.Request.Query["conversationId"].FirstOrDefault() : null;
        string? conversationId = userContext.IsAuthenticated
            ? context.Request.RouteValues["conversationId"]?.ToString() ?? taskConversation ?? headerId : null;
        string? targetEndpoint = null;
        if (routeTable is CompositeRouteTable { Discovery: { } discovery }
            && !string.IsNullOrWhiteSpace(tenantId) && !string.IsNullOrWhiteSpace(conversationId)
            && !userContext.Claims.ContainsKey("oa.agent"))
        {
            try
            {
                var store = context.RequestServices.GetRequiredService<IConversationProviderStore>();
                var binding = await store.GetAsync(tenantId, conversationId, context.RequestAborted).ConfigureAwait(false);
                targetEndpoint = discovery.BoundEndpoint(binding?.EngineId, conversationId);
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException or JsonException)
            {
                // A failed affinity read must not disable snapshot/static fallback.
                RouterLog.DiscoveryUnexpectedError(logger, ex);
            }
        }
        targetEndpoint ??= routeTable.GetTargetEndpoint("chat", tenantId, conversationId);
        if (string.IsNullOrWhiteSpace(targetEndpoint))
        {
            return ServiceUnavailable(context, "no-engine-available", "NoEngineAvailable",
                conversationQueryPath != null ? "Unable to determine a target Engine endpoint for this request."
                    : "No Engine is available to serve this request.");
        }

        string pathAndQuery = conversationQueryPath ?? $"{context.Request.Path}{context.Request.QueryString}";
        string targetUrl = $"{targetEndpoint.TrimEnd('/')}{pathAndQuery}";
        string traceId = AgentProblemDetails.ResolveTraceId(context);
        ForwarderError error;
        try
        {
            error = await forwarder.SendAsync(
                context,
                targetEndpoint,
                httpClient,
                requestConfig,
                (_, proxyRequest) =>
                {
                    if (conversationQueryPath is not null)
                    {
                        proxyRequest.Method = HttpMethod.Get;
                    }
                    return ForwardingContextBuilder.ApplyAsync(proxyRequest, new Uri(targetUrl), traceId);
                }).ConfigureAwait(false);
        }
        catch
        {
            RouterMeter.RecordForward("other", succeeded: false);
            throw;
        }
        RouterMeter.RecordForward("other", error == ForwarderError.None);
        if (error == ForwarderError.None)
        {
            context.RequestServices.GetService<IEndpointHealthTracker>()?.ReportSuccess(targetEndpoint);
            return Results.Empty;
        }

        context.RequestServices.GetService<IEndpointHealthTracker>()?.ReportFailure(targetEndpoint);
        RouterLog.DownstreamQuarantined(logger, targetEndpoint);

        bool isShare = context.Request.Path.StartsWithSegments(OpenAgent.Contracts.Files.IFileShareService.RoutePrefix);
        RouterLog.ForwardingFailed(
            logger,
            isShare ? null : context.GetForwarderErrorFeature()?.Exception,
            error,
            isShare ? "/api/v1/share/[redacted]" : context.Request.Path,
            targetEndpoint,
            isShare ? "[redacted]" : targetUrl,
            userContext.UserId,
            tenantId,
            traceId);
        RouterMeter.RecordForwardingFailure("other", error.ToString());
        return ServiceUnavailable(context, "forwarding-failed", "ForwardingFailed",
            $"Forwarding to the Engine failed ({error}).");
    }

    private static IResult ServiceUnavailable(HttpContext context, string type, string title, string detail) =>
        TypedResults.Problem(AgentProblemDetails.Create(
            $"{AgentProblemDetails.TypePrefix}/{type}",
            title,
            StatusCodes.Status503ServiceUnavailable,
            detail,
            context.Request.Path,
            AgentProblemDetails.ResolveTraceId(context),
            ("errorCode", (int)AgentErrorCode.DependencyUnavailable)));
}
