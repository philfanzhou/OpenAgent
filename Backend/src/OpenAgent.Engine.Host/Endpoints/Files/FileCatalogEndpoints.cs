using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Host.Middleware;

namespace OpenAgent.Engine.Host.Endpoints.Files;

internal static class FileCatalogEndpoints
{
    internal static void MapFileCatalog(this RouteGroupBuilder group)
    {
        group.MapGet("/files/catalog", ListAsync).WithName("ListMyFiles").WithTags("File");
        group.MapGet("/files/catalog/{fileId}/content", ReadAsync).WithName("ReadMyFile").WithTags("File");
        group.MapPost("/files/{fileId}/reference", ReferenceAsync).WithName("ReferenceMyFile").WithTags("File");
    }

    private static Task<FileCatalogPage> ListAsync(
        [FromServices] IFileCatalog catalog, [FromServices] IOptions<FileAssetOptions> options,
        HttpContext context, CancellationToken cancellationToken,
        string source = "uploads", string keyword = "", int skip = 0, int take = 20)
    {
        if (source is not ("all" or "uploads" or "outputs" or "shares") || keyword.Length > 256
            || skip is < 0 or > int.MaxValue - 100 || take is < 1 or > 100)
        {
            throw new AgentException(AgentErrorCode.InvalidRequest, "Invalid file source, keyword or page.");
        }
        if (!options.Value.Enabled && source != "shares")
        {
            throw new AgentException(AgentErrorCode.DependencyUnavailable, "File assets are not enabled.");
        }
        return catalog.ListAsync(CreateScope(context), source, keyword.Trim(), skip, take, cancellationToken);
    }

    // A new upload need not have any conversation yet. Keep existing chat reads reference-scoped.
    private static async Task<IResult> ReadAsync(
        [FromServices] IFileAssetService files, HttpContext context, string fileId, CancellationToken cancellationToken,
        bool preview = false)
    {
        FileAssetScope scope = CreateScope(context);
        FileAsset asset = await GetOwnedReadyAsync(files, fileId, scope, cancellationToken).ConfigureAwait(false);
        if (preview)
        {
            const int previewLimit = 512 * 1024;
            byte[] bytes = await files.ReadPreviewAsync(asset.ObjectKey, scope, previewLimit, cancellationToken).ConfigureAwait(false);
            context.Response.Headers.CacheControl = "private, no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            return TypedResults.File(bytes, asset.MediaType, asset.FileName);
        }

        return FileDownloadResult.Create(
            context,
            (destination, ct) => files.CopyObjectToAsync(asset.ObjectKey, scope, destination, ct, asset.Length),
            asset.MediaType,
            asset.FileName,
            asset.Length);
    }

    private static async Task<FileCatalogItem> ReferenceAsync(
        [FromServices] IFileAssetService files, [FromServices] IFileCatalog catalog,
        HttpContext context, string fileId, [FromBody] ReferenceRequest request, CancellationToken cancellationToken)
    {
        FileAssetScope scope = CreateScope(context, request.ConversationId);
        FileAsset asset = await GetOwnedReadyAsync(files, fileId, scope, cancellationToken).ConfigureAwait(false);
        // An unsent draft has no conversation ID. FileAssetRequestResolver binds it on first send.
        if (scope.ConversationId != null)
        {
            if (string.IsNullOrWhiteSpace(scope.ConversationId)
                || !await catalog.OwnsConversationAsync(scope, cancellationToken).ConfigureAwait(false))
            {
                throw new AgentException(AgentErrorCode.NotFound, "Conversation not found.");
            }
            await files.EnsureReferencesAsync([fileId], scope, cancellationToken).ConfigureAwait(false);
            if (await files.GetReferencedAsync(fileId, scope, cancellationToken).ConfigureAwait(false) == null)
            {
                throw new AgentException(AgentErrorCode.DependencyUnavailable, "File reference is unavailable.");
            }
        }
        return new(asset.FileId, asset.FileName, asset.MediaType, asset.Length, asset.CreatedAt,
            asset.Source == FileAssetSource.UserUpload ? "uploads" : "outputs", scope.ConversationId);
    }

    private static async Task<FileAsset> GetOwnedReadyAsync(IFileAssetService files, string fileId,
        FileAssetScope scope, CancellationToken cancellationToken)
    {
        FileAsset? asset = await files.GetAsync(fileId, scope, cancellationToken).ConfigureAwait(false);
        if (asset == null || asset.OwnerUserId != scope.UserId || asset.TenantId != scope.TenantId)
        {
            throw new AgentException(AgentErrorCode.NotFound, "File not found.");
        }
        if (asset.State != FileAssetState.Ready || string.IsNullOrWhiteSpace(asset.ObjectKey))
        {
            throw new AgentException(AgentErrorCode.DependencyUnavailable, "File is not ready.");
        }
        FileObjectTenantScope.EnsureTenantPartition(asset.ObjectKey, scope.TenantId);
        return asset;
    }

    private static FileAssetScope CreateScope(HttpContext context, string? conversationId = null) => new()
    {
        TenantId = AgentEndpointRequestMapper.RequireTenant(context),
        UserId = context.GetAgentRequest().User.UserId,
        ConversationId = conversationId
    };

    internal sealed record ReferenceRequest(string? ConversationId);
}
