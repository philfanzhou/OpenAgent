using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Files;
using OpenAgent.Engine.Host.Extensions;
using OpenAgent.Engine.Host.Endpoints.Files;
using OpenAgent.Engine.Hosting;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public class HostingTests
{
    [Fact]
    public void UseAgentHost_MapsPrometheusMetricsEndpoint()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRouting();
        builder.Services.AddAgentHost(builder.Configuration, options =>
        {
            options.EnableCors = false;
            options.EnableSwagger = false;
            options.EnableJwtAuth = false;
            options.EnableHealthChecks = false;
            options.EnableOpenTelemetry = true;
        });

        var app = builder.Build();
        app.UseAgentHost(builder.Configuration);

        var routePatterns = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern.RawText)
            .ToList();

        Assert.Contains("/metrics", routePatterns);
    }

    [Fact]
    public void MapAgentEndpoints_PreservesBusinessRouteContract()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRouting();

        var app = builder.Build();
        app.MapAgentEndpoints();

        var routeEndpoints = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .ToList();

        var expected = new[]
        {
            ("/api/v1/agent/chat", "POST", "Chat", "Agent"),
            ("/api/v1/agent/chat/intent", "POST", "IntentRecognition", "Agent"),
            ("/api/v1/agent/chat/stream", "POST", "ChatStream", "Agent"),
            ("/api/v1/agent/files", "POST", "UploadFileAsset", "File"),
            ("/api/v1/agent/files/{fileId}", "GET", "GetFileAsset", "File"),
            ("/api/v1/agent/files/{fileId}/content", "GET", "GetFileAssetContent", "File"),
            ("/api/v1/agent/files/{fileId}/download", "GET", "DownloadFileAsset", "File"),
            ("/api/v1/agent/files/catalog", "GET", "ListMyFiles", "File"),
            ("/api/v1/agent/files/catalog/{fileId}/content", "GET", "ReadMyFile", "File"),
            ("/api/v1/agent/files/{fileId}/reference", "POST", "ReferenceMyFile", "File"),
            ("/api/v1/agent/files/{fileId}/share", "POST", "CreateFileShareLink", "File"),
            ("/api/v1/agent/files/object", "GET", "GetObjectAssetContent", "File"),
            ("/api/v1/agent/files/shares", "GET", "ListFileShareLinks", "File"),
            ("/api/v1/agent/files/shares/{shareId}", "DELETE", "RevokeFileShareLink", "File"),
            ("/api/v1/agent/agents", "GET", "ListAgents", "Agent"),
            ("/api/v1/agent/provider/conversations/{conversationId}", "GET", "ResolveProviderConversation", "Agent Provider"),
            ("/api/v1/agent/current-roles", "GET", "CurrentPlatformRoles", "Agent"),
            ("/api/v1/agent/me/memory", "GET", "GetAccountMemory", "Agent"),
            ("/api/v1/agent/me/memory", "PUT", "PutAccountMemory", "Agent"),
            ("/api/v1/agent/me/memory", "DELETE", "DeleteAccountMemory", "Agent"),
            ("/api/v1/agent/me", "GET", "CurrentAgentUser", "Agent"),
            ("/api/v1/agent/health-report", "GET", "AgentHealthReport", "Agent"),
            ("/api/v1/agent/models", "GET", "AvailableAgentModels", "Agent"),
            ("/api/v1/agent/runtimes", "GET", "AvailableAgentRuntimes", "Agent"),
            ("/api/v1/agent/conversations", "GET", "ListConversations", "Conversation"),
            ("/api/v1/agent/conversations", "POST", "CreateConversation", "Conversation"),
            ("/api/v1/agent/conversations/search", "GET", "SearchConversations", "Conversation"),
            ("/api/v1/agent/conversation-directory", "GET", "PageConversationDirectory", "Conversation"),
            ("/api/v1/agent/conversation-directory", "POST", "ChangeConversationDirectory", "Conversation"),
            ("/api/v1/agent/conversations/{conversationId}", "GET", "GetConversation", "Conversation"),
            ("/api/v1/agent/conversations/{conversationId}", "DELETE", "DeleteConversation", "Conversation"),
            ("/api/v1/agent/conversations/{conversationId}/stream", "GET", "ResumeConversationStream", "Conversation"),
            ("/api/v1/agent/conversations/{conversationId}/cancel", "POST", "CancelConversation", "Conversation"),
            ("/api/v1/agent/conversations/{conversationId}/branches", "POST", "CreateConversationBranch", "Conversation"),
            ("/api/v1/agent/conversations/{conversationId}/llm-interactions", "GET", "ListConversationLlmInteractions", "Conversation"),
            ("/api/v1/agent/tasks", "GET", "ListChatTasks", "Chat tasks"),
            ("/api/v1/agent/tasks/{turnId}/stop", "POST", "StopChatTask", "Chat tasks"),
            ("/api/v1/agent/conversations/{conversationId}/approvals", "GET", "ListConversationApprovals", "Conversation"),
            ("/api/v1/agent/conversations/{conversationId}/approvals/{approvalId}", "GET", "GetConversationApproval", "Conversation"),
            ("/api/v1/agent/conversations/{conversationId}/approvals/{approvalId}/approve", "POST", "ApproveConversationApproval", "Conversation"),
            ("/api/v1/agent/conversations/{conversationId}/approvals/{approvalId}/deny", "POST", "DenyConversationApproval", "Conversation")
        };

        var actual = routeEndpoints
            .Where(endpoint => endpoint.RoutePattern.RawText?.StartsWith("/api/v1/agent", StringComparison.Ordinal) == true)
            .Select(endpoint =>
            {
                IHttpMethodMetadata methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()!;
                IEndpointNameMetadata name = endpoint.Metadata.GetMetadata<IEndpointNameMetadata>()!;
                ITagsMetadata tags = endpoint.Metadata.GetMetadata<ITagsMetadata>()!;
                return (
                    endpoint.RoutePattern.RawText!,
                    methods.HttpMethods.Single(),
                    name.EndpointName!,
                    tags.Tags.Single());
            })
            .OrderBy(route => route.Item1)
            .ToArray();

        Assert.Equal(expected.OrderBy(route => route.Item1), actual);
        Assert.All(routeEndpoints, endpoint =>
            Assert.NotNull(endpoint.Metadata.GetMetadata<IAuthorizeData>()));
        Assert.DoesNotContain(
            routeEndpoints,
            endpoint => endpoint.RoutePattern.RawText?.StartsWith(
                "/api/v1/admin",
                StringComparison.Ordinal) == true);
    }

    [Fact]
    public void MapFileShareDownloads_MapsAnonymousShareRoute()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRouting();

        var app = builder.Build();
        app.MapFileShareDownloads();

        var shareEndpoints = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText?
                .StartsWith(IFileShareService.RoutePrefix, StringComparison.Ordinal) == true)
            .ToList();

        RouteEndpoint route = Assert.Single(shareEndpoints);
        Assert.Equal($"{IFileShareService.RoutePrefix}/{{token}}", route.RoutePattern.RawText);
        // 分享链接令牌本身就是凭证：下载端点不挂授权，也不进入租户上下文。
        Assert.Null(route.Metadata.GetMetadata<IAuthorizeData>());
    }
}
