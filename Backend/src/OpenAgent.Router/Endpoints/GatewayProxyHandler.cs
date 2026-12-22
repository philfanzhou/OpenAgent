using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Hosting.Errors;
using OpenAgent.Router.Observability;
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
        string? targetEndpoint;
        if (conversationQueryPath is not null)
        {
            targetEndpoint = routeTable.GetTargetEndpoint("chat", tenantId, headerId);
            if (string.IsNullOrEmpty(targetEndpoint))
            {
                return ServiceUnavailable(context, "no-engine-available", "NoEngineAvailable",
                    "Unable to determine a target Engine endpoint for this request.");
            }
        }
        else
        {
            string? conversationId = userContext.IsAuthenticated
                ? context.Request.RouteValues["conversationId"]?.ToString() ?? headerId : null;
            targetEndpoint = routeTable.GetTargetEndpoint("chat", tenantId, conversationId);
            if (string.IsNullOrWhiteSpace(targetEndpoint))
            {
                return ServiceUnavailable(context, "no-engine-available", "NoEngineAvailable",
                    "No Engine is available to serve this request.");
            }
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
