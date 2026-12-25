using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Host.Middleware;

namespace OpenAgent.Engine.Host.Endpoints.Provider;

internal static class AgentProviderEndpoints
{
    internal static void MapAgentProviderContract(this RouteGroupBuilder group)
    {
        group.MapGet("/provider/conversations/{conversationId}", ResolveConversationAsync)
            .WithName("ResolveProviderConversation")
            .WithTags("Agent Provider");
    }

    internal static async Task<Results<NoContent, NotFound, UnauthorizedHttpResult>> ResolveConversationAsync(
        [FromServices] IConversationQueryService queryService,
        HttpContext context,
        string conversationId,
        CancellationToken cancellationToken)
    {
        IAgentUserContext serviceUser = context.GetAgentRequest().User;
        if (!serviceUser.IsAuthenticated)
        {
            return TypedResults.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(serviceUser.TenantId))
        {
            return TypedResults.Unauthorized();
        }

        ConversationHeader? record = await queryService.GetHeaderAsync(
            serviceUser.TenantId,
            conversationId,
            cancellationToken).ConfigureAwait(false);
        return record != null
            && record.TenantId == serviceUser.TenantId && record.ConversationId == conversationId
            && !record.IsDeletedByUser
            && record.Type == ConversationType.User
            && string.Equals(record.UserId, serviceUser.UserId, StringComparison.Ordinal)
            ? TypedResults.NoContent()
            : TypedResults.NotFound();
    }
}
