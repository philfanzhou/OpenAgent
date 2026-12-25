using System.Diagnostics;
using OpenAgent.Contracts.Security;
using OpenAgent.Router.Observability;
using OpenAgent.Router.Options;

namespace OpenAgent.Router.Middleware;

internal sealed class QueryCacheMiddleware(
    RequestDelegate next,
    ILogger<QueryCacheMiddleware> logger,
    RouterCacheSettings settings)
{
    public async Task InvokeAsync(
        HttpContext context,
        IAgentUserContext userContext,
        IQueryCache queryCache)
    {
        if (context.Request.Headers.ContainsKey(IdempotencyMiddleware.DailyTask) || !userContext.IsAuthenticated
            || RouterCachePolicy.IsStreamingRequest(context.Request)
            || !RequestBodySnapshot.IsJsonContentType(context.Request))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        RequestBodySnapshot snapshot = await RequestBodySnapshot.GetAsync(
            context,
            settings.MaxRequestBodyBytes).ConfigureAwait(false);
        if (!RouterCachePolicy.IsQueryRequestCacheable(context.Request, snapshot))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        string? tenantId = userContext.TenantId;
        string route = RouterCacheKeyFactory.GetRouteIdentity(context.Request);
        string requestDigest = RouterCacheKeyFactory.GetRequestDigest(context.Request, snapshot);
        string cacheKey = RouterCacheKeyFactory.GetQueryKey(
            tenantId ?? string.Empty,
            userContext.UserId,
            route,
            requestDigest);

        try
        {
            CachedResponse? cached = await queryCache.GetAsync(
                cacheKey,
                context.RequestAborted).ConfigureAwait(false);
            if (cached != null)
            {
                RouterLog.QueryCacheHit(
                    logger,
                    RouterRequestMetadata.GetAction(context),
                    userContext.UserId,
                    tenantId,
                    context.Request.Headers["X-Conversation-Id"].FirstOrDefault(),
                    Activity.Current?.Id ?? context.TraceIdentifier);
                RouterMeter.RecordCacheHit("query");
                await cached.ReplayAsync(context).ConfigureAwait(false);
                return;
            }
        }
        catch (Exception exception) when (
            exception is not OperationCanceledException
            || !context.RequestAborted.IsCancellationRequested)
        {
            RouterLog.QueryCacheFailed(logger, exception, route);
            await next(context).ConfigureAwait(false);
            return;
        }

        Stream destination = context.Response.Body;
        var capture = new LimitedCaptureStream(destination, settings.MaxResponseBodyBytes);
        context.Response.Body = capture;
        try
        {
            await next(context).ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = destination;
        }

        if (!capture.IsComplete || !RouterCachePolicy.IsQueryResponseCacheable(context.Response))
        {
            return;
        }

        try
        {
            await queryCache.SetAsync(
                cacheKey,
                new CachedResponse(
                    context.Response.StatusCode,
                    context.Response.ContentType,
                    capture.GetCapturedBody()),
                settings.QueryTimeToLive,
                context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (exception is not OperationCanceledException)
            {
                RouterLog.QueryCacheFailed(logger, exception, route);
            }
        }
    }
}
