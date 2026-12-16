using System.Diagnostics;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Hosting;
using OpenAgent.Router.Endpoints;
using OpenAgent.Router.Security;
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
        app.MapMethods("/api/v1/agent/conversation-directory", [HttpMethods.Get, HttpMethods.Post],
            (HttpContext context, IHttpForwarder forwarder, IAgentUserContext userContext,
                IRouteTable routeTable, ILogger<Program> logger) =>
                GatewayProxyHandler.HandleAsync(context, forwarder, userContext, routeTable,
                    logger, httpClient, requestConfig, requireAuthentication: true))
            .WithName("RouterConversationDirectory")
            .WithTags("Conversations");
        app.MapGet("/api/v1/agent/conversations", (
            HttpContext context, IHttpForwarder forwarder, IAgentUserContext userContext,
            IRouteTable routeTable, ILogger<Program> logger, int skip = 0, int take = 20) =>
            ConversationQueryProxyHandler.HandleAsync(
                context, forwarder, userContext, routeTable, logger, httpClient, requestConfig,
                $"/api/v1/agent/conversations?skip={skip}&take={take}"))
            .WithName("RouterListConversations")
            .WithTags("Conversations");
        app.MapGet("/api/v1/agent/conversations/search", (
            HttpContext context, IHttpForwarder forwarder, IAgentUserContext userContext,
            IRouteTable routeTable, ILogger<Program> logger,
            string keyword = "", int skip = 0, int take = 20) =>
            ConversationQueryProxyHandler.HandleAsync(
                context, forwarder, userContext, routeTable, logger, httpClient, requestConfig,
                $"/api/v1/agent/conversations/search?keyword={Uri.EscapeDataString(keyword)}&skip={skip}&take={take}"))
            .WithName("RouterSearchConversations")
            .WithTags("Conversations");
        app.MapMethods(
            "/api/v1/agent/conversations/{conversationId}",
            [HttpMethods.Get, HttpMethods.Delete],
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
                    requestConfig,
                    requireAuthentication: true))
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
        app.MapPost("/api/v1/agent/conversations/{conversationId}/branches",
            (HttpContext context, IHttpForwarder forwarder, IAgentUserContext userContext,
                IRouteTable routeTable, ILogger<Program> logger) =>
                GatewayProxyHandler.HandleAsync(context, forwarder, userContext, routeTable,
                    logger, httpClient, requestConfig, requireAuthentication: true))
            .WithName("RouterCreateConversationBranch")
            .WithTags("Conversations");
        app.MapPost(
            "/api/v1/agent/conversations/{conversationId}/cancel",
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
                    requestConfig,
                    requireAuthentication: true))
            .WithName("RouterCancelConversation")
            .WithTags("Conversations");
        app.MapGet(
            "/api/v1/agent/conversations/{conversationId}/llm-interactions",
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
                    requestConfig,
                    requireAuthentication: true))
            .WithName("RouterListLlmInteractions")
            .WithTags("Conversations");
        app.MapGet("/api/v1/agent/me", (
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
                requestConfig,
                requireAuthentication: true))
            .WithName("RouterCurrentUser")
            .WithTags("Agent Catalog");
        app.MapGet("/api/v1/agent/runtimes", (
            HttpContext context, IHttpForwarder forwarder, IAgentUserContext userContext,
            IRouteTable routeTable, ILogger<Program> logger) =>
            GatewayProxyHandler.HandleAsync(context, forwarder, userContext, routeTable, logger,
                httpClient, requestConfig, requireAuthentication: true))
            .WithName("RouterAvailableAgentRuntimes");
        // File assets are owned by Engine, but clients use the Router as their
        // single API origin. Preserve multipart request bodies and binary
        // responses by forwarding every file method through YARP.
        app.MapMethods(
            "/api/v1/agent/files/{**path}",
            [HttpMethods.Get, HttpMethods.Post],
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
                    requestConfig,
                    requireAuthentication: true))
            .WithName("RouterFiles")
            .WithTags("Files");
        app.MapDelete("/api/v1/agent/files/shares/{shareId}", (
            HttpContext context, IHttpForwarder forwarder, IAgentUserContext userContext,
            IRouteTable routeTable, ILogger<Program> logger) =>
            GatewayProxyHandler.HandleAsync(context, forwarder, userContext, routeTable, logger,
                httpClient, requestConfig, requireAuthentication: true))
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
        roleAccess.MapGet("/users/summary", ForwardAuthenticatedAsync);
        roleAccess.MapPost("/roles", ForwardAuthenticatedAsync);
        roleAccess.MapPost("/invitations", ForwardAuthenticatedAsync);
        roleAccess.MapPut("/users/{userId:guid}", ForwardAuthenticatedAsync);
        roleAccess.MapPut("/invitations/{invitationId:guid}", ForwardAuthenticatedAsync);
        roleAccess.MapDelete("/invitations/{invitationId:guid}", ForwardAuthenticatedAsync);
        roleAccess.MapPut("/agents/{agentId}", ForwardAuthenticatedAsync);

        app.MapGet("/api/v1/agent/tasks", ForwardAuthenticatedAsync).WithName("RouterListChatTasks");
        app.MapPost("/api/v1/agent/tasks/{turnId}/stop", ForwardAuthenticatedAsync).WithName("RouterStopChatTask");

        var approvals = app.MapGroup("/api/v1/agent/conversations/{conversationId}/approvals").WithTags("Conversation");
        approvals.MapGet("", ForwardAuthenticatedAsync);
        approvals.MapGet("/{approvalId}", ForwardAuthenticatedAsync);
        approvals.MapPost("/{approvalId}/approve", ForwardAuthenticatedAsync);
        approvals.MapPost("/{approvalId}/deny", ForwardAuthenticatedAsync);
        app.MapGet("/api/v1/agent/models", ForwardAuthenticatedAsync).WithName("RouterAvailableModels");

        Task<IResult> ForwardAuthenticatedAsync(
            HttpContext context,
            IHttpForwarder forwarder,
            IAgentUserContext userContext,
            IRouteTable routeTable,
            ILogger<Program> logger) =>
            GatewayProxyHandler.HandleAsync(
                context, forwarder, userContext, routeTable, logger, httpClient, requestConfig,
                requireAuthentication: true);

        IHostEnvironment environment = app.ServiceProvider.GetRequiredService<IHostEnvironment>();
        if (environment.IsDevelopment())
        {
            // The management proxy forwards to Engine management endpoints and does
            // not establish a production authorization boundary. Keep it
            // unreachable outside Development.
            app.MapMethods(
                "/api/v1/admin/{**path}",
                [HttpMethods.Get, HttpMethods.Post, HttpMethods.Put, HttpMethods.Delete, HttpMethods.Patch],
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
                        requestConfig,
                        requireAuthentication: true))
                .WithName("RouterAdminProxy")
                .WithTags("Admin");
        }
        return app;
    }
}
