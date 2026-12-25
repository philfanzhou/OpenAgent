using System.Diagnostics;
using System.Text.Json;
using OpenAgent.Contracts.Security;
using OpenAgent.Router.Observability;
using OpenAgent.Router.Options;

namespace OpenAgent.Router.Middleware;

internal sealed class IdempotencyMiddleware(
    RequestDelegate next,
    ILogger<IdempotencyMiddleware> logger,
    RouterCacheSettings settings)
{
    internal const string DailyTask = "X-OpenAgent-Daily-Task";
    private const int MaxIdempotencyKeyLength = 256;

    // Service and delegated identities use oa.context. Their daily claims must still go
    // through shared admission, but ordinary requests keep bypassing both caches.
    internal static bool AppliesTo(HttpContext context) =>
        context.Request.Path.StartsWithSegments("/api/v1/agent/chat")
        && (!context.Items.ContainsKey("oa.context") || context.Request.Headers.ContainsKey(DailyTask));

    public async Task InvokeAsync(
        HttpContext context,
        IAgentUserContext userContext,
        IIdempotencyStore store)
    {
        var request = context.Request;
        bool daily = request.Headers.TryGetValue(DailyTask, out var schedule);
        if (daily && (schedule.Count != 1 || string.IsNullOrWhiteSpace(schedule[0])
            || request.Headers.ContainsKey("Idempotency-Key") || !HttpMethods.IsPost(request.Method)
            || request.Path != "/api/v1/agent/chat" || RouterCachePolicy.IsStreamingRequest(request)))
        {
            await WriteProblemAsync(context, 400, "Daily tasks require a single name and a non-streaming chat request.");
            return;
        }
        if (!userContext.IsAuthenticated || RouterCachePolicy.IsStreamingRequest(request))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        string? clientKey = daily ? schedule[0] : request.Headers["Idempotency-Key"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(clientKey))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        if (clientKey.Length > MaxIdempotencyKeyLength)
        {
            await WriteProblemAsync(
                context,
                StatusCodes.Status400BadRequest,
                daily ? "The daily task name exceeds 256 characters." : "The Idempotency-Key header exceeds 256 characters.").ConfigureAwait(false);
            return;
        }

        RequestBodySnapshot snapshot = await RequestBodySnapshot.GetAsync(
            context,
            settings.MaxRequestBodyBytes).ConfigureAwait(false);
        if (snapshot.IsOversized)
        {
            await WriteProblemAsync(
                context,
                StatusCodes.Status413PayloadTooLarge,
                "The request body is too large for idempotent processing.").ConfigureAwait(false);
            return;
        }

        if (snapshot.Digest.Length == 0)
        {
            if (daily) { await WriteProblemAsync(context, 400, "Daily tasks require JSON."); return; }
            await next(context).ConfigureAwait(false);
            return;
        }

        string? tenantId = userContext.TenantId;
        string route = daily ? "daily:" + DateTimeOffset.UtcNow.AddHours(8).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture)
            : RouterCacheKeyFactory.GetRouteIdentity(request);
        string requestDigest = RouterCacheKeyFactory.GetRequestDigest(context.Request, snapshot);
        string storageKey = RouterCacheKeyFactory.GetIdempotencyKey(
            tenantId ?? string.Empty,
            userContext.UserId,
            route,
            clientKey);
        string ownerToken = Guid.NewGuid().ToString("N");

        IdempotencyAcquireResult acquisition;
        try
        {
            if (daily && !store.IsDistributed)
            {
                await WriteProblemAsync(context, 503, "Daily tasks require shared Redis.");
                return;
            }
            acquisition = await store.AcquireAsync(
                storageKey,
                requestDigest,
                ownerToken,
                daily ? TimeSpan.FromDays(1) : settings.IdempotencyPendingTimeToLive,
                context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is not OperationCanceledException
            || !context.RequestAborted.IsCancellationRequested)
        {
            if (daily)
            {
                logger.LogWarning("Daily task admission unavailable ({Type}).", exception.GetType().Name);
                await WriteProblemAsync(context, 503, "Daily task admission unavailable.");
                return;
            }
            RouterLog.IdempotencyCacheCheckFailed(
                logger,
                exception,
                RouterRequestMetadata.GetAction(context),
                clientKey,
                Activity.Current?.Id ?? context.TraceIdentifier);
            await next(context).ConfigureAwait(false);
            return;
        }

        if (daily)
        {
            // Keep the claim even on downstream failure. Never replay a potentially committed external action.
            if (acquisition.Status == IdempotencyAcquireStatus.Acquired) await next(context).ConfigureAwait(false);
            else await WriteProblemAsync(context, 409, "Daily task already claimed.");
            return;
        }

        if (acquisition.Status == IdempotencyAcquireStatus.Completed
            && acquisition.Response != null)
        {
            RouterLog.IdempotencyCacheHit(
                logger,
                RouterRequestMetadata.GetAction(context),
                clientKey,
                userContext.UserId,
                tenantId,
                Activity.Current?.Id ?? context.TraceIdentifier);
            RouterMeter.RecordCacheHit("idempotency");
            await acquisition.Response.ReplayAsync(context).ConfigureAwait(false);
            return;
        }

        if (acquisition.Status is IdempotencyAcquireStatus.InProgress
            or IdempotencyAcquireStatus.RequestMismatch)
        {
            if (acquisition.Status == IdempotencyAcquireStatus.InProgress)
            {
                context.Response.Headers.RetryAfter = "1";
            }

            string detail = acquisition.Status == IdempotencyAcquireStatus.RequestMismatch
                ? "The Idempotency-Key was already used with a different request."
                : "A request with the same Idempotency-Key is already in progress.";
            await WriteProblemAsync(
                context,
                StatusCodes.Status409Conflict,
                detail).ConfigureAwait(false);
            return;
        }

        Stream destination = context.Response.Body;
        var capture = new LimitedCaptureStream(destination, settings.MaxResponseBodyBytes);
        context.Response.Body = capture;
        try
        {
            await next(context).ConfigureAwait(false);
        }
        catch
        {
            await ReleaseSafelyAsync(store, storageKey, requestDigest, ownerToken).ConfigureAwait(false);
            throw;
        }
        finally
        {
            context.Response.Body = destination;
        }

        if (!RouterCachePolicy.IsSuccessful(context.Response.StatusCode)
            || RouterCachePolicy.IsStreamingContentType(context.Response.ContentType)
            || !capture.IsComplete)
        {
            await ReleaseSafelyAsync(store, storageKey, requestDigest, ownerToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await store.CompleteAsync(
                storageKey,
                requestDigest,
                ownerToken,
                new CachedResponse(
                    context.Response.StatusCode,
                    context.Response.ContentType,
                    capture.GetCapturedBody()),
                settings.IdempotencyTimeToLive,
                context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (exception is not OperationCanceledException)
            {
                RouterLog.IdempotencyCacheCheckFailed(
                    logger,
                    exception,
                    RouterRequestMetadata.GetAction(context),
                    clientKey,
                    Activity.Current?.Id ?? context.TraceIdentifier);
            }

            await ReleaseSafelyAsync(store, storageKey, requestDigest, ownerToken).ConfigureAwait(false);
        }
    }

    private static async Task WriteProblemAsync(
        HttpContext context,
        int statusCode,
        string detail)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            title = "Idempotency conflict",
            status = statusCode,
            detail
        });
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/problem+json";
        context.Response.ContentLength = body.Length;
        await context.Response.Body.WriteAsync(body, context.RequestAborted).ConfigureAwait(false);
    }

    private async Task ReleaseSafelyAsync(
        IIdempotencyStore store,
        string storageKey,
        string requestDigest,
        string ownerToken)
    {
        using CancellationTokenSource cleanup = new(TimeSpan.FromSeconds(2));
        try
        {
            await store.ReleaseAsync(
                storageKey,
                requestDigest,
                ownerToken,
                cleanup.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            RouterLog.IdempotencyReleaseFailed(logger, exception, storageKey);
        }
    }
}
