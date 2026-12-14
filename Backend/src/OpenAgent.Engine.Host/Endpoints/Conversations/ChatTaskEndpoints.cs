using Microsoft.AspNetCore.Mvc;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Host.Streaming;

namespace OpenAgent.Engine.Host.Endpoints.Conversations;

internal static class ChatTaskEndpoints
{
    internal static void MapChatTasks(this RouteGroupBuilder group)
    {
        group.MapGet("/tasks", ListAsync).WithName("ListChatTasks").WithTags("Chat tasks");
        group.MapPost("/tasks/{turnId}/stop", StopAsync).WithName("StopChatTask").WithTags("Chat tasks");
    }

    private static async Task<IResult> ListAsync(HttpContext context, [FromServices] IChatTaskStore store,
        CancellationToken ct, string? state = null, string? conversationId = null, long? before = null, int take = 25)
    {
        if (state is not (null or "queued" or "running" or "waiting_approval" or "completed" or "failed" or "cancelled" or "interrupted"))
            return TypedResults.BadRequest();
        context.Response.Headers.CacheControl = "no-store";
        var user = context.GetAgentRequest().User;
        var page = await store.ListAsync(AgentEndpointRequestMapper.RequireTenant(context), user.UserId, state,
            conversationId, before, take, ct).ConfigureAwait(false);
        return TypedResults.Ok(page);
    }

    private static async Task<IResult> StopAsync(HttpContext context, string turnId, [FromQuery] string conversationId,
        [FromQuery] Guid instanceId, [FromServices] IChatTaskStore store,
        [FromServices] ConversationRunRegistry runs, CancellationToken ct)
    {
        var user = context.GetAgentRequest().User;
        var key = new ChatTaskKey(AgentEndpointRequestMapper.RequireTenant(context), user.UserId,
            conversationId, turnId, instanceId);
        string status = await store.RequestStopAsync(key, ct).ConfigureAwait(false);
        if (status == "not_found") return TypedResults.NotFound();
        if (status == "instance_unavailable") return TypedResults.Conflict(new { status });
        if (status == "requested") runs.StopExact(key);
        return TypedResults.Ok(new { status });
    }
}
