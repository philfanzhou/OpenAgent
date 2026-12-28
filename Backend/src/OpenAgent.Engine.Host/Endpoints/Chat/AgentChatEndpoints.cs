using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Primitives;
using OpenAgent.Contracts.Requests;
using OpenAgent.Application.Execution;
using OpenAgent.Engine.Host.Endpoints;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Host.Streaming;

namespace OpenAgent.Engine.Host.Endpoints.Chat;

internal static class AgentChatEndpoints
{
    // Set to false to restore stateless intent recognition without changing the Provider contract.
    private const bool PersistIntentConversations = true;
    private const string AgentTag = "Agent";

    internal static void MapAgentChat(this RouteGroupBuilder group)
    {
        group.MapPost("/chat", ExecuteAsync)
            .WithName("Chat")
            .WithTags(AgentTag);

        group.MapPost("/chat/intent", ExecuteIntentAsync)
            .WithName("IntentRecognition")
            .WithTags(AgentTag);

        group.MapPost("/chat/stream", ExecuteStreamAsync)
            .WithName("ChatStream")
            .WithTags(AgentTag);

    }

    private static async Task CheckContinuationAsync(ChatRequest request, HttpContext context, CancellationToken ct)
    {
        var user = context.GetAgentRequest().User;
        if (!user.Claims.TryGetValue(AgentClaimTypes.Agent, out var agent)) return;
        var id = OpenAgent.Engine.Hosting.ChatRequestContext.ReadString(request.Context, "conversationId")
            ?? FirstOrNull(context.Request.Headers["X-Conversation-Id"]);
        if (id == null) return;
        var store = context.RequestServices.GetRequiredService<IConversationQueryService>();
        var record = await store.GetRecordAsync(user.TenantId!, id, ct).ConfigureAwait(false);
        if (record == null || record.IsDeletedByUser || record.Type != ConversationType.User
            || record.TenantId != user.TenantId || record.UserId != user.UserId || record.AgentId != agent)
            throw new AgentException(AgentErrorCode.NotFound, "Conversation was not found.");
    }

    private static string? FirstOrNull(StringValues values) =>
        values.Count > 0 ? values[0] : null;

    private static async Task<ChatResponse> ExecuteAsync(
        [FromBody] ChatRequest request,
        [FromServices] RuntimeAgentExecutor executor,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        await CheckContinuationAsync(request, context, cancellationToken).ConfigureAwait(false);
        AgentRequest executionRequest = AgentEndpointRequestMapper.CreateAgentRequest(request, context);
        AgentResponse response = await executor.ExecuteAsync(
            executionRequest,
            context.GetAgentRequest().User,
            cancellationToken).ConfigureAwait(false);
        return new ChatResponse
        {
            Message = response.Content,
            Usage = response.TokenUsage,
            ModelId = response.ModelId,
            ConversationId = response.ConversationId
        };
    }

    private static async Task<ChatResponse> ExecuteIntentAsync(
        [FromBody] ChatRequest request,
        [FromServices] RuntimeAgentExecutor executor,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        AgentRequest executionRequest = AgentEndpointRequestMapper.CreateAgentRequest(
            request,
            context,
            createConversation: PersistIntentConversations);
        AgentResponse response = await executor.ExecuteAsync(
            executionRequest,
            context.GetAgentRequest().User,
            cancellationToken).ConfigureAwait(false);
        return new ChatResponse
        {
            Message = response.Content,
            Usage = response.TokenUsage,
            ModelId = response.ModelId,
            ConversationId = response.ConversationId
        };
    }

    private static async Task ExecuteStreamAsync(
        [FromBody] ChatRequest request,
        [FromServices] ConversationRunRegistry runs,
        [FromServices] ILogger<Program> logger,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        await CheckContinuationAsync(request, context, cancellationToken).ConfigureAwait(false);
        AgentRequest executionRequest = AgentEndpointRequestMapper.CreateAgentRequest(request, context);
        ConversationRun run = runs.Start(executionRequest, context.GetAgentRequest().User);
        await AgentStreamWriter.WriteSseStreamAsync(
            context,
            run,
            executionRequest.TraceId!,
            executionRequest.ConversationId!,
            logger,
            cancellationToken).ConfigureAwait(false);
    }
}
