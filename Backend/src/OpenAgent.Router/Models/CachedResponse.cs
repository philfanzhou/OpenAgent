namespace OpenAgent.Router;

public sealed record CachedResponse(int StatusCode, string? ContentType, byte[] Body)
{
    internal async Task ReplayAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCode;
        context.Response.ContentType = ContentType;
        context.Response.ContentLength = Body.Length;
        await context.Response.Body.WriteAsync(Body, context.RequestAborted).ConfigureAwait(false);
    }
}
