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
                context, forwarder, userContext, routeTable, logger, httpClient, requestConfig,
                requireAuthentication: true);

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

        app.MapGet("/api/v1/agent/agents", (
            IAgentCatalogService catalog,
            IAgentUserContext userContext,
            HttpContext context,
            CancellationToken cancellationToken) =>
            AgentCatalogEndpointHandler.HandleAsync(
                catalog,
                userContext,
                context,
                cancellationToken))
            .WithName("RouterListAgents")
            .WithTags("Agent Catalog");
        // Compatibility alias retained for clients that predate /api/v1/agent/agents;
        // hidden from OpenAPI docs to avoid a duplicate operation.
        app.MapGet("/api/v1/agents", (
            IAgentCatalogService catalog,
            IAgentUserContext userContext,
            HttpContext context,
            CancellationToken cancellationToken) =>
            AgentCatalogEndpointHandler.HandleAsync(
                catalog,
                userContext,
                context,
                cancellationToken))
            .ExcludeFromDescription();
        app.MapGet("/api/v1/agent/conversations", (
            HttpContext context, IHttpForwarder forwarder, IAgentUserContext userContext,
            IRouteTable routeTable, ILogger<Program> logger, int skip = 0, int take = 20) =>
            GetEndpointHandler.HandleAsync(
                context, forwarder, userContext, routeTable, logger, httpClient, requestConfig,
                $"/api/v1/agent/conversations?skip={skip}&take={take}", conversationIdFromHeader: true))
            .WithName("RouterListConversations")
            .WithTags("Conversations");
        app.MapGet("/api/v1/agent/conversations/search", (
            HttpContext context, IHttpForwarder forwarder, IAgentUserContext userContext,
            IRouteTable routeTable, ILogger<Program> logger,
            string keyword = "", int skip = 0, int take = 20) =>
            GetEndpointHandler.HandleAsync(
                context, forwarder, userContext, routeTable, logger, httpClient, requestConfig,
                $"/api/v1/agent/conversations/search?keyword={Uri.EscapeDataString(keyword)}&skip={skip}&take={take}",
                conversationIdFromHeader: true))
            .WithName("RouterSearchConversations")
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
                    streamingRequestConfig,
                    requireAuthentication: true))
            .WithName("RouterResumeConversationStream")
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
        app.MapGet("/api/v1/agent/models", ForwardAuthenticatedAsync)
            .WithName("RouterAvailableModels");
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
        IHostEnvironment environment = app.ServiceProvider.GetRequiredService<IHostEnvironment>();
        if (environment.IsDevelopment())
        {
            // The management proxy forwards to Engine management endpoints and does
            // not establish a production authorization boundary. Keep it
            // unreachable outside Development.
            app.MapMethods(
                "/api/v1/admin/{**path}",
                [HttpMethods.Get, HttpMethods.Post, HttpMethods.Put, HttpMethods.Delete, HttpMethods.Patch],
                ForwardAuthenticatedAsync)
                .WithName("RouterAdminProxy")
                .WithTags("Admin");
        }
        return app;
    }
}
