using System.Text.Json;
using OpenAgent.Contracts.Files;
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
        string? conversationQueryPath = null)
    {
        if (userContext == null || !userContext.IsAuthenticated)
        {
            return TypedResults.Problem(AgentProblemDetails.AuthenticationRequired(
                "Authentication is required.", context));
        }

        string? tenantId = userContext.TenantId;
        string? headerId = context.Request.Headers["X-Conversation-Id"].FirstOrDefault();
        // StopTask binds conversationId from the query. Route to the same run even with a stale UI header.
        string? taskConversation = context.Request.RouteValues.ContainsKey("turnId")
            ? context.Request.Query["conversationId"].FirstOrDefault() : null;
        string? conversationId = context.Request.RouteValues["conversationId"]?.ToString() ?? taskConversation ?? headerId;
        string? targetEndpoint = null;
        if (routeTable is CompositeRouteTable { Discovery: { } discovery }
            && !string.IsNullOrWhiteSpace(tenantId) && !string.IsNullOrWhiteSpace(conversationId)
            && !userContext.Claims.ContainsKey(AgentClaimTypes.Agent))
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
        return await ForwardAsync(context, forwarder, logger, httpClient, requestConfig, targetEndpoint,
            pathAndQuery, userContext, conversationQueryPath is not null).ConfigureAwait(false);
    }

    // Only this fixed GET route accepts a token instead of a user identity.
    internal static Task<IResult> DownloadShareAsync(
        string token, HttpContext context, IHttpForwarder forwarder, IRouteTable routeTable,
        ILogger logger, HttpMessageInvoker httpClient, ForwarderRequestConfig requestConfig)
    {
        if (!Guid.TryParseExact(token, "N", out _))
            return Task.FromResult<IResult>(Results.NotFound());

        string? endpoint = routeTable.GetTargetEndpoint("chat");
        if (string.IsNullOrWhiteSpace(endpoint))
            return Task.FromResult(ServiceUnavailable(context, "no-engine-available", "NoEngineAvailable",
                "No Engine is available to serve this request.", IFileShareService.RoutePrefix));

        return ForwardAsync(context, forwarder, logger, httpClient, requestConfig, endpoint,
            $"{IFileShareService.RoutePrefix}/{token}", userContext: null, forceGet: true);
    }

    private static async Task<IResult> ForwardAsync(
        HttpContext context, IHttpForwarder forwarder, ILogger logger,
        HttpMessageInvoker httpClient, ForwarderRequestConfig requestConfig,
        string targetEndpoint, string pathAndQuery, IAgentUserContext? userContext, bool forceGet)
    {
        bool shareDownload = userContext is null;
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
                    if (forceGet)
                    {
                        proxyRequest.Method = HttpMethod.Get;
                    }
                    if (shareDownload)
                    {
                        proxyRequest.Headers.Clear();
                    }
                    return ForwardingContextBuilder.ApplyAsync(proxyRequest, new Uri(targetUrl), traceId,
                        propagateBaggage: !shareDownload);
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

        string logPath = shareDownload ? IFileShareService.RoutePrefix : context.Request.Path.ToString();
        RouterLog.ForwardingFailed(
            logger,
            shareDownload ? null : context.GetForwarderErrorFeature()?.Exception,
            error,
            logPath,
            targetEndpoint,
            shareDownload ? "[redacted]" : targetUrl,
            userContext?.UserId ?? "anonymous",
            userContext?.TenantId,
            traceId);
        RouterMeter.RecordForwardingFailure("other", error.ToString());
        return ServiceUnavailable(context, "forwarding-failed", "ForwardingFailed",
            $"Forwarding to the Engine failed ({error}).", shareDownload ? logPath : null);
    }

    private static IResult ServiceUnavailable(HttpContext context, string type, string title, string detail, string? instance = null) =>
        TypedResults.Problem(AgentProblemDetails.Create(
            $"{AgentProblemDetails.TypePrefix}/{type}",
            title,
            StatusCodes.Status503ServiceUnavailable,
            detail,
            instance ?? context.Request.Path,
            AgentProblemDetails.ResolveTraceId(context),
            ("errorCode", (int)AgentErrorCode.DependencyUnavailable)));
}
