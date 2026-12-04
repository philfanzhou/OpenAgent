using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Hosting.Errors;
using OpenAgent.Router.Observability;
using Yarp.ReverseProxy.Forwarder;

namespace OpenAgent.Router.Endpoints;

internal static class ConversationQueryProxyHandler
{
    internal static async Task<IResult> HandleAsync(
        HttpContext context,
        IHttpForwarder forwarder,
        IAgentUserContext userContext,
        IRouteTable routeTable,
        ILogger logger,
        HttpMessageInvoker httpClient,
        ForwarderRequestConfig requestConfig,
        string targetPath)
    {
        if (userContext == null || !userContext.IsAuthenticated)
        {
            return TypedResults.Problem(AgentProblemDetails.AuthenticationRequired(
                "Authentication is required.", context));
        }

        var tenantId = userContext.TenantId;
        var conversationId = context.Request.Headers["X-Conversation-Id"].FirstOrDefault();
        var targetEndpoint = routeTable.GetTargetEndpoint("chat", tenantId, conversationId);
        if (string.IsNullOrEmpty(targetEndpoint))
        {
            return TypedResults.Problem(AgentProblemDetails.Create(
                $"{AgentProblemDetails.TypePrefix}/no-engine-available",
                "NoEngineAvailable",
                StatusCodes.Status503ServiceUnavailable,
                "Unable to determine a target Engine endpoint for this request.",
                context.Request.Path,
                AgentProblemDetails.ResolveTraceId(context),
                ("errorCode", (int)AgentErrorCode.DependencyUnavailable)));
        }

        var targetUrl = $"{targetEndpoint.TrimEnd('/')}{targetPath}";
        var traceId = AgentProblemDetails.ResolveTraceId(context);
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
                    proxyRequest.Method = HttpMethod.Get;
                    return ForwardingContextBuilder.ApplyAsync(
                        proxyRequest,
                        new Uri(targetUrl),
                        traceId);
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

        RouterLog.ForwardingFailed(
            logger, context.GetForwarderErrorFeature()?.Exception, error, targetPath,
            targetEndpoint, targetUrl, userContext.UserId, tenantId, traceId);
        RouterMeter.RecordForwardingFailure("other", error.ToString());
        return TypedResults.Problem(AgentProblemDetails.Create(
            $"{AgentProblemDetails.TypePrefix}/forwarding-failed",
            "ForwardingFailed",
            StatusCodes.Status503ServiceUnavailable,
            $"Forwarding to the Engine failed ({error}).",
            context.Request.Path,
            AgentProblemDetails.ResolveTraceId(context),
            ("errorCode", (int)AgentErrorCode.DependencyUnavailable)));
    }
}
