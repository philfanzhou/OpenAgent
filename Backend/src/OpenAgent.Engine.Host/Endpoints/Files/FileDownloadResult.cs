using Microsoft.AspNetCore.Http.HttpResults;
using OpenAgent.Contracts.Files;

namespace OpenAgent.Engine.Host.Endpoints.Files;

internal static class FileDownloadResult
{
    internal static PushStreamHttpResult Create(HttpContext context, FileDownload download, bool inline = false) =>
        Create(context, download.CopyToAsync, download.MediaType, inline ? null : download.FileName, download.Length);

    internal static PushStreamHttpResult Create(
        HttpContext context,
        Func<Stream, CancellationToken, Task> copy,
        string mediaType,
        string? fileName = null,
        long? length = null)
    {
        HttpResponse response = context.Response;
        response.Headers.CacheControl = "private, no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        response.ContentLength = length;
        return TypedResults.Stream(async destination =>
        {
            try
            {
                await copy(destination, context.RequestAborted).ConfigureAwait(false);
            }
            catch when (!response.HasStarted)
            {
                // 首字节之前仍可由统一错误中间件写 ProblemDetails，不能带上附件头或文件长度。
                response.ContentLength = null;
                response.ContentType = null;
                response.Headers.Remove("Content-Disposition");
                throw;
            }
        }, mediaType, fileName);
    }
}
