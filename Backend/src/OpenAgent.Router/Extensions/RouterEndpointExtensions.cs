using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Security;
using OpenAgent.Router.Endpoints;
using Yarp.ReverseProxy.Forwarder;

namespace OpenAgent.Router;

public static class RouterEndpointExtensions
{
    public static IEndpointRouteBuilder MapRouterEndpoints(this IEndpointRouteBuilder app)
    {
        var configuration = app.ServiceProvider.GetRequiredService<IConfiguration>();
        HttpMessageInvoker httpClient = ForwardingContextBuilder.CreateClient(configuration);
        var requestConfig = new ForwarderRequestConfig { ActivityTimeout = TimeSpan.FromSeconds(100) };
        ForwarderRequestConfig streamingRequestConfig = AgentForwarder.CreateStreamingRequestConfig(configuration);

        Task<IResult> ForwardAuthenticatedAsync(
            HttpContext context,
            IHttpForwarder forwarder,
            IAgentUserContext userContext,
            IRouteTable routeTable,
            ILogger<Program> logger) =>
            GatewayProxyHandler.HandleAsync(
                context, forwarder, userContext, routeTable, logger, httpClient, requestConfig);

        app.MapPost("/api/v1/agent/chat/{*action}", (
            string? action,
            HttpContext context,
            IAgentProviderRegistry providers,
            IAgentForwarder agentForwarder,
            IAgentUserContext userContext,
            ILogger<Program> logger,
            CancellationToken cancellationToken) =>
            ChatEndpointHandler.HandleAsync(
                action, context, providers, agentForwarder, userContext, logger, cancellationToken))
            .AddEndpointFilter<AgentSelectionFilter>()
            .WithName("RouterChat")
            .WithTags("Chat");

        static Task<IResult> ListAgentsAsync(
            IAgentCatalogService catalog,
            IAgentUserContext userContext,
            HttpContext context,
            CancellationToken cancellationToken) =>
            AgentCatalogEndpointHandler.HandleAsync(catalog, userContext, context, cancellationToken);

        app.MapGet("/api/v1/agent/agents", ListAgentsAsync)
            .WithName("RouterListAgents")
            .WithTags("Agent Catalog");
        // Keep the legacy alias out of OpenAPI to avoid a duplicate operation.
        app.MapGet("/api/v1/agents", ListAgentsAsync)
            .ExcludeFromDescription();
        app.MapMethods("/api/v1/agent/conversation-directory", [HttpMethods.Get, HttpMethods.Post],
            ForwardAuthenticatedAsync)
            .WithName("RouterConversationDirectory")
            .WithTags("Conversations");

        app.MapGet("/api/v1/agent/conversations", (
            HttpContext context, IHttpForwarder forwarder, IAgentUserContext userContext,
            IRouteTable routeTable, ILogger<Program> logger, int skip = 0, int take = 20) =>
            GatewayProxyHandler.HandleAsync(
                context, forwarder, userContext, routeTable, logger, httpClient, requestConfig,
                conversationQueryPath: $"/api/v1/agent/conversations?skip={skip}&take={take}"))
            .WithName("RouterListConversations")
            .WithTags("Conversations");
        app.MapGet("/api/v1/agent/conversations/search", (
            HttpContext context, IHttpForwarder forwarder, IAgentUserContext userContext,
            IRouteTable routeTable, ILogger<Program> logger,
            string keyword = "", int skip = 0, int take = 20) =>
            GatewayProxyHandler.HandleAsync(
                context, forwarder, userContext, routeTable, logger, httpClient, requestConfig,
                conversationQueryPath: $"/api/v1/agent/conversations/search?keyword={Uri.EscapeDataString(keyword)}&skip={skip}&take={take}"))
            .WithName("RouterSearchConversations")
            .WithTags("Conversations");
        // Explicit empty-conversation creation for API integrators (the body is forwarded as-is).
        app.MapPost("/api/v1/agent/conversations", ForwardAuthenticatedAsync)
            .WithName("RouterCreateConversation")
            .WithTags("Conversations");
        app.MapMethods(
            "/api/v1/agent/conversations/{conversationId}",
            [HttpMethods.Get, HttpMethods.Delete],
            ForwardAuthenticatedAsync)
            .WithName("RouterGetOrDeleteConversation")
            .WithTags("Conversations");
        app.MapGet(
            "/api/v1/agent/conversations/{conversationId}/stream",
            (
                HttpContext context,
                IHttpForwarder forwarder,
                IAgentUserContext userContext,
                IRouteTable routeTable,
                ILogger<Program> logger) =>
                GatewayProxyHandler.HandleAsync(
                    context,
                    forwarder,
                    userContext,
                    routeTable,
                    logger,
                    httpClient,
                    streamingRequestConfig))
            .WithName("RouterResumeConversationStream")
            .WithTags("Conversations");
        app.MapPost("/api/v1/agent/conversations/{conversationId}/branches", ForwardAuthenticatedAsync)
            .WithName("RouterCreateConversationBranch")
            .WithTags("Conversations");
        app.MapPost(
            "/api/v1/agent/conversations/{conversationId}/cancel",
            ForwardAuthenticatedAsync)
            .WithName("RouterCancelConversation")
            .WithTags("Conversations");
        app.MapGet(
            "/api/v1/agent/conversations/{conversationId}/llm-interactions",
            ForwardAuthenticatedAsync)
            .WithName("RouterListLlmInteractions")
            .WithTags("Conversations");
        const string ApprovalPath = "/api/v1/agent/conversations/{conversationId}/approvals";
        app.MapGet(ApprovalPath, ForwardAuthenticatedAsync)
            .WithName("RouterListConversationApprovals").WithTags("Conversations");
        app.MapGet(ApprovalPath + "/{approvalId}", ForwardAuthenticatedAsync)
            .WithName("RouterGetConversationApproval").WithTags("Conversations");
        app.MapPost(ApprovalPath + "/{approvalId}/approve", ForwardAuthenticatedAsync)
            .WithName("RouterApproveConversationApproval").WithTags("Conversations");
        app.MapPost(ApprovalPath + "/{approvalId}/deny", ForwardAuthenticatedAsync)
            .WithName("RouterDenyConversationApproval").WithTags("Conversations");

        app.MapGet("/api/v1/agent/me", ForwardAuthenticatedAsync)
            .WithName("RouterCurrentUser")
            .WithTags("Agent Catalog");
        app.MapGet("/api/v1/agent/runtimes", ForwardAuthenticatedAsync)
            .WithName("RouterAvailableAgentRuntimes");
        // File assets are owned by Engine, but clients use the Router as their
        // single API origin. Preserve multipart request bodies and binary
        // responses by forwarding every file method through YARP.
        app.MapMethods(
            "/api/v1/agent/files/{**path}",
            [HttpMethods.Get, HttpMethods.Post],
            ForwardAuthenticatedAsync)
            .WithName("RouterFiles")
            .WithTags("Files");
        app.MapDelete("/api/v1/agent/files/shares/{shareId}", ForwardAuthenticatedAsync)
            .WithName("RouterRevokeFileShare").WithTags("Files");
        app.MapGet(IFileShareService.RoutePrefix + "/{token:guid}", (
            HttpContext context, IHttpForwarder forwarder, IAgentUserContext userContext,
            IRouteTable routeTable, ILogger<Program> logger) =>
            GatewayProxyHandler.HandleAsync(context, forwarder, userContext, routeTable, logger,
                httpClient, requestConfig, requireAuthentication: false))
            .WithName("RouterDownloadFileShare").WithTags("Files");
        RouteGroupBuilder roleAccess = app.MapGroup("/api/v1/admin/role-access").WithTags("Agent Role Access");
        roleAccess.MapGet("/configuration", ForwardAuthenticatedAsync);
        roleAccess.MapGet("/users", ForwardAuthenticatedAsync);
        roleAccess.MapGet("/users/match", ForwardAuthenticatedAsync);
        roleAccess.MapGet("/users/summary", ForwardAuthenticatedAsync);
        roleAccess.MapPost("/roles", ForwardAuthenticatedAsync);
        roleAccess.MapPost("/invitations", ForwardAuthenticatedAsync);
        roleAccess.MapPut("/users/{userId:guid}", ForwardAuthenticatedAsync);
        roleAccess.MapDelete("/users/{userId:guid}", ForwardAuthenticatedAsync);
        roleAccess.MapPut("/invitations/{invitationId:guid}", ForwardAuthenticatedAsync);
        roleAccess.MapDelete("/invitations/{invitationId:guid}", ForwardAuthenticatedAsync);
        roleAccess.MapPut("/agents/{agentId}", ForwardAuthenticatedAsync);

        app.MapMethods("/api/v1/agent/me/memory", [HttpMethods.Get, HttpMethods.Put, HttpMethods.Delete],
            ForwardAuthenticatedAsync).WithName("RouterAccountMemory");
        app.MapGet("/api/v1/agent/tasks", ForwardAuthenticatedAsync).WithName("RouterListChatTasks");
        app.MapPost("/api/v1/agent/tasks/{turnId}/stop", ForwardAuthenticatedAsync).WithName("RouterStopChatTask");

        app.MapGet("/api/v1/agent/health-report", ForwardAuthenticatedAsync).WithName("RouterAgentHealthReport");
        app.MapGet("/api/v1/agent/models", ForwardAuthenticatedAsync).WithName("RouterAvailableModels");

        app.MapMethods(
            "/api/v1/admin/{**path}",
            [HttpMethods.Get, HttpMethods.Post, HttpMethods.Put, HttpMethods.Delete, HttpMethods.Patch],
            ForwardAuthenticatedAsync)
            .WithName("RouterAdminProxy")
            .WithTags("Admin");
        return app;
    }
}
