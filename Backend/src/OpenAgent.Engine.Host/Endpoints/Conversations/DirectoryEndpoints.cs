using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Engine.Host.Streaming;
using OpenAgent.Engine.Hosting.Errors;

namespace OpenAgent.Engine.Host.Endpoints.Conversations;

internal static class DirectoryEndpoints
{
    internal static void MapDirectory(this RouteGroupBuilder group)
    {
        group.MapGet("/conversation-directory", PageAsync).WithName("PageConversationDirectory").WithTags("Conversation");
        group.MapPost("/conversation-directory", ChangeAsync).WithName("ChangeConversationDirectory").WithTags("Conversation");
    }

    private static async Task<IResult> PageAsync(
        [FromServices] IConversationDirectory directory, HttpContext context, CancellationToken cancellationToken,
        string? keyword = null, bool archived = false, bool favorite = false, string? cursor = null, int take = 40)
    {
        ConversationCursor? after = null;
        if (cursor != null)
        {
            try
            {
                if (cursor.Length <= 1024)
                    after = JsonSerializer.Deserialize<ConversationCursor>(Convert.FromBase64String(cursor));
            }
            catch (Exception e) when (e is FormatException or JsonException)
            {
                return TypedResults.Problem(AgentProblemDetails.Invalid("Invalid cursor", context));
            }
            if (after?.ConversationId is not { Length: > 0 and <= 64 } || after.LastMessageAt.Offset != TimeSpan.Zero)
                return TypedResults.Problem(AgentProblemDetails.Invalid("Invalid cursor", context));
        }
        if (keyword?.Length > 512)
            return TypedResults.Problem(AgentProblemDetails.Invalid("Keyword too long", context));
        var page = await directory.PageAsync(AgentEndpointRequestMapper.RequireTenant(context),
            keyword, archived, favorite, after, take, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(new
        {
            page.Items,
            NextCursor = page.Next == null ? null : Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(page.Next))
        });
    }

    private static async Task<IResult> ChangeAsync(
        [FromServices] IConversationDirectory directory, [FromServices] IConversationLock locks,
        [FromServices] ConversationRunRegistry runs, [FromServices] ILogger<Program> logger,
        HttpContext context, ConversationChange change, CancellationToken cancellationToken)
    {
        if (!change.Valid)
            return TypedResults.Problem(AgentProblemDetails.Invalid("Invalid conversation changes", context));
        string tenant = AgentEndpointRequestMapper.RequireTenant(context);
        List<ConversationChangeResult> results = [];
        foreach (string id in change.ConversationIds)
        {
            try
            {
                await using var handle = await locks.TryAcquireAsync(tenant, id, TimeSpan.FromSeconds(30), cancellationToken)
                    .ConfigureAwait(false);
                if (handle is not { IsHeld: true } || runs.Find(tenant, id) != null)
                    results.Add(new(id, "busy"));
                else
                    results.Add(await directory.ChangeAsync(tenant, id, change, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(e, "Conversation change failed for {ConversationId}", id);
                if (results.Count == 0 || results[^1].ConversationId != id) results.Add(new(id, "failed"));
            }
        }
        return TypedResults.Ok(results);
    }
}
