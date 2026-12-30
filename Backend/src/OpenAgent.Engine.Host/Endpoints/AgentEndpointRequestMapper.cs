using System.Text.Json;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Hosting;
using OpenAgent.Engine.Host.Middleware;

namespace OpenAgent.Engine.Host.Endpoints;

internal static class AgentEndpointRequestMapper
{
    internal static AgentRequest CreateAgentRequest(
        ChatRequest request,
        HttpContext context,
        bool createConversation = true)
    {
        if (request.FileIds is null)
        {
            throw new AgentException(AgentErrorCode.InvalidRequest, "fileIds must be an array of file IDs.");
        }

        AgentRequestFeature feature = context.GetAgentRequest();
        string? conversationId = createConversation
            ? ReadContextString(request.Context, ChatRequestContext.ConversationIdKey)
                ?? context.Request.Headers["X-Conversation-Id"].FirstOrDefault()
                ?? Guid.NewGuid().ToString()
            : null;
        Dictionary<string, string>? externalContext = request.Context?
            .Where(item => !ChatRequestContext.IsReservedKey(item.Key))
            .ToDictionary(item => item.Key, item => item.Value?.ToString() ?? string.Empty);
        return new AgentRequest
        {
            Query = request.Message,
            AgentId = ReadContextString(request.Context, ChatRequestContext.AgentIdKey)
                ?? context.Request.Headers["X-Agent-Id"].FirstOrDefault(),
            RuntimeId = ReadContextString(request.Context, ChatRequestContext.RuntimeIdKey),
            LlmProfileId = ReadContextString(request.Context, ChatRequestContext.LlmProfileIdKey)
                ?? context.Request.Headers["X-OpenAgent-Llm-Profile-Id"].FirstOrDefault(),
            ConversationId = conversationId,
            ConversationType = ReadContextEnum(
                request.Context,
                ChatRequestContext.ConversationTypeKey,
                ConversationType.User),
            TraceId = feature.TraceId,
            ClientType = ReadContextEnum(
                request.Context,
                ChatRequestContext.ClientTypeKey,
                ClientType.Web),
            ScopeId = context.Items[AgentClaimTypes.Scope] as string,
            ExternalContext = context.Items[AgentClaimTypes.Context] as Dictionary<string, string> ?? externalContext,
            FileIds = request.FileIds
                .Where(fileId => !string.IsNullOrWhiteSpace(fileId))
                .Distinct(StringComparer.Ordinal)
                .ToArray()
        };
    }

    internal static string RequireTenant(HttpContext context)
    {
        return context.GetAgentRequest().User.TenantId
            ?? throw new TenantDataIsolationException(null, null, "TenantId is required but not provided");
    }

    private static string? ReadContextString(Dictionary<string, object>? context, string key)
    {
        try
        {
            return ChatRequestContext.ReadString(context, key);
        }
        catch (JsonException)
        {
            throw new AgentException(AgentErrorCode.InvalidRequest, $"The chat request context property '{key}' must be a string.");
        }
    }

    private static TEnum ReadContextEnum<TEnum>(
        Dictionary<string, object>? context,
        string key,
        TEnum fallback)
        where TEnum : struct, Enum
    {
        string? value = ReadContextString(context, key);
        return Enum.TryParse(value, ignoreCase: true, out TEnum result)
            && Enum.IsDefined(result)
            ? result
            : fallback;
    }
}
