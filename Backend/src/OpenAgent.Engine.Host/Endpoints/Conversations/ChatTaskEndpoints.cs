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
        [FromServices] ConversationRunRegistry runs, CancellationToken ct, string? state = null, string? conversationId = null, long? before = null, int take = 25)
    {
        if (state is not (null or "queued" or "running" or "waiting_approval" or "completed" or "failed" or "cancelled" or "interrupted"))
            return TypedResults.BadRequest();
        context.Response.Headers.CacheControl = "no-store";
        var user = context.GetAgentRequest().User;
        var page = await store.ListAsync(AgentEndpointRequestMapper.RequireTenant(context), user.UserId, state,
            conversationId, before, take, key => runs.FindExact(key) != null, ct).ConfigureAwait(false);
        var items = page.Items.Select(item =>
        {
            if (!item.CanStop) return item;
            var key = new ChatTaskKey(AgentEndpointRequestMapper.RequireTenant(context), user.UserId,
                item.ConversationId, item.TurnId);
            var run = runs.FindExact(key);
            return run == null ? item
                : item with { CanStop = run.CanCancel, StopRequested = run.StopRequested };
        }).ToArray();
        return TypedResults.Ok(page with { Items = items });
    }

    private static async Task<IResult> StopAsync(HttpContext context, string turnId, [FromQuery] string conversationId,
        [FromServices] IChatTaskStore store,
        [FromServices] ConversationRunRegistry runs, CancellationToken ct)
    {
        var user = context.GetAgentRequest().User;
        var key = new ChatTaskKey(AgentEndpointRequestMapper.RequireTenant(context), user.UserId,
            conversationId, turnId);
        return await StopExactAsync(key, store, runs, ct, context.RequestServices.GetService<IChatTaskSignals>()).ConfigureAwait(false);
    }

    internal static async Task<IResult> StopExactAsync(ChatTaskKey key, IChatTaskStore store,
        ConversationRunRegistry runs, CancellationToken ct, IChatTaskSignals? signals = null)
    {
        // The stream may already have delivered the turn id while the history insert is pending.
        if (runs.StopExact(key)) return TypedResults.Ok(new { status = "requested" });
        string status = await store.GetStopStatusAsync(key, ct).ConfigureAwait(false);
        if (status == "not_found") return TypedResults.NotFound();
        if (status == "finished") return TypedResults.Ok(new { status });
        var result = signals == null ? ChatTaskSignal.Missing : await signals.RequestStopAsync(key, ct).ConfigureAwait(false);
        return result switch
        {
            ChatTaskSignal.Stopping => TypedResults.Ok(new { status = "requested" }),
            ChatTaskSignal.Unavailable => TypedResults.Json(new { status = "unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable),
            _ => TypedResults.Conflict(new { status = "not_running" })
        };
    }
}
