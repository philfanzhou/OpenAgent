using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using System.Globalization;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Config;
using OpenAgent.Engine.Host.Endpoints;
using OpenAgent.Engine.Hosting.Errors;

namespace OpenAgent.Engine.Host.Endpoints.Admin.Mcp;

internal static class McpConfigurationEndpoints
{
    private const string AgentConfigReadScope = "agent.config.read";
    private const string AgentConfigWriteScope = "agent.config.write";
    private const string CapabilityTestScope = "capability.test";
    private const string AdminMcpTag = "Admin MCP";

    internal static void MapMcpConfigurationEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/mcp/{id}/tools", McpToolEndpoints.ListAsync);
        group.MapPut("/mcp/{id}/tools", McpToolEndpoints.SetAsync);
        group.MapPost("/mcp/{id}/tools/test", McpToolEndpoints.TestAsync);
        group.MapGet("/mcp", ListMcpAsync)
            .WithName("ListMcpServers")
            .WithTags(AdminMcpTag);

        group.MapGet("/mcp/{id}", GetMcpAsync)
            .WithName("GetMcpServer")
            .WithTags(AdminMcpTag);

        group.MapPut("/mcp/{id}", SaveMcpAsync)
            .WithName("SaveMcpServer")
            .WithTags(AdminMcpTag);

        group.MapPut("/mcp/{id}/agents", SetMcpAgentsAsync)
            .WithName("SetMcpServerAgents")
            .WithTags(AdminMcpTag);

        group.MapDelete("/mcp/{id}", DeleteMcpAsync)
            .WithName("DeleteMcpServer")
            .WithTags(AdminMcpTag);

        group.MapPost("/mcp/test-connection", TestMcpAsync)
            .WithName("TestMcpConnection")
            .WithTags(AdminMcpTag);
    }

    // 归属 Agent 全部无权限的 server 不出现在列表里；响应里的 agentIds 只含当前用户可见的 Agent。
    private static async Task<Results<Ok<IReadOnlyList<McpServerConfig>>, ProblemHttpResult>> ListMcpAsync(
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!HasScope(context, AgentConfigReadScope))
            return Forbidden(context, AgentConfigReadScope);
        AccessScope scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<McpServerConfig> servers = await ownership
            .ListMcpAsync(RequireTenant(context), scope, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok<IReadOnlyList<McpServerConfig>>(servers.Select(ConfigurationRedactor.RedactMcpServer).ToList());
    }

    private static async Task<Results<Ok<McpServerConfig>, ProblemHttpResult>> GetMcpAsync(
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        string id,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!HasScope(context, AgentConfigReadScope))
            return Forbidden(context, AgentConfigReadScope);
        AccessScope scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
        McpServerConfig? server = await ownership
            .GetMcpAsync(RequireTenant(context), id, scope, cancellationToken).ConfigureAwait(false);
        return server == null
            ? McpServerNotFound(context, id)
            : TypedResults.Ok(ConfigurationRedactor.RedactMcpServer(server));
    }

    private static async Task<Results<Ok<McpServerConfig>, ProblemHttpResult>> SaveMcpAsync(
        string id,
        [FromBody] McpServerConfig server,
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!HasScope(context, AgentConfigWriteScope))
            return Forbidden(context, AgentConfigWriteScope);
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(server.Name))
            return TypedResults.Problem(AgentProblemDetails.Invalid("MCP requires an id and name.", context));
        if (string.IsNullOrWhiteSpace(server.Url))
            return TypedResults.Problem(AgentProblemDetails.Invalid("MCP requires a URL.", context));
        if (!McpServerName.IsValid(id))
            return TypedResults.Problem(AgentProblemDetails.Invalid(McpServerName.Requirements, context));
        server.Name = id;
        // 定义保存不管理工具启停：新 server 从全启用开始，已有 server 的停用列表由仓储保留。
        server.DisabledTools = [];
        try
        {
            AccessScope scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
            McpServerConfig? saved = await ownership
                .SaveMcpAsync(RequireTenant(context), server, scope, cancellationToken,
                    context.RequestServices.GetService<IAgentSecretResolver>()).ConfigureAwait(false);
            // 已存在但对当前用户不可见的 server 与不存在同样返回 404。
            return saved == null
                ? McpServerNotFound(context, id)
                : TypedResults.Ok(ConfigurationRedactor.RedactMcpServer(saved));
        }
        catch (ResourceOwnershipException exception)
        {
            return OwnershipProblem(exception, context);
        }
    }

    private static async Task<Results<Ok<McpServerConfig>, ProblemHttpResult>> SetMcpAgentsAsync(
        string id,
        [FromBody] AgentOwnershipRequest request,
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!HasScope(context, AgentConfigWriteScope))
            return Forbidden(context, AgentConfigWriteScope);
        try
        {
            AccessScope scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
            McpServerConfig? saved = await ownership
                .SetMcpAgentsAsync(RequireTenant(context), id, request.AgentIds, scope, cancellationToken).ConfigureAwait(false);
            return saved == null
                ? McpServerNotFound(context, id)
                : TypedResults.Ok(ConfigurationRedactor.RedactMcpServer(saved));
        }
        catch (ResourceOwnershipException exception)
        {
            return OwnershipProblem(exception, context);
        }
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteMcpAsync(
        string id,
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!HasScope(context, AgentConfigWriteScope))
            return Forbidden(context, AgentConfigWriteScope);
        try
        {
            AccessScope scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
            bool deleted = await ownership
                .DeleteMcpAsync(RequireTenant(context), id, scope, cancellationToken).ConfigureAwait(false);
            return deleted ? TypedResults.NoContent() : McpServerNotFound(context, id);
        }
        catch (ResourceOwnershipException exception)
        {
            return OwnershipProblem(exception, context);
        }
    }

    private static async Task<Results<Ok<McpConnectionTestResult>, ProblemHttpResult>> TestMcpAsync(
        [FromBody] McpServerConfig server,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!HasScope(context, CapabilityTestScope))
            return Forbidden(context, CapabilityTestScope);
        _ = RequireTenant(context);
        if (string.IsNullOrWhiteSpace(server.Url)
            || !Uri.TryCreate(server.Url, UriKind.Absolute, out Uri? endpoint)
            || (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps))
            return TypedResults.Problem(AgentProblemDetails.Invalid("MCP requires an absolute HTTP or HTTPS URL.", context));
        if (!Enum.IsDefined(server.Type))
            return TypedResults.Problem(AgentProblemDetails.Invalid("MCP type must be Http or SSE.", context));
        if (server.ProtocolVersion is not null
            && !DateOnly.TryParseExact(server.ProtocolVersion, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _))
            return TypedResults.Problem(AgentProblemDetails.Invalid("MCP protocolVersion must be a date in yyyy-MM-dd format.", context));

        McpServerConfig? existing = null;
        if (server.TokenHeader is "Authorization" or "X-API-Key" && string.IsNullOrWhiteSpace(server.Token)
            && !string.IsNullOrWhiteSpace(server.Name))
            existing = await McpToolEndpoints.ServerAsync(context, server.Name, cancellationToken).ConfigureAwait(false);
        if (ResourceOwnership.PrepareToken(server, existing) is { } issue)
            return TypedResults.Problem(AgentProblemDetails.Invalid(issue, context));
        McpCredential? credential = null;
        if (server.TokenHeader != null)
        {
            credential = string.IsNullOrEmpty(server.Token)
                ? await McpToolEndpoints.CredentialAsync(context, existing!, cancellationToken).ConfigureAwait(false)
                : new McpCredential(server.TokenHeader, server.Token);
        }
        return TypedResults.Ok(await McpConnectionDiagnostic.TestAsync(
            endpoint, server.Type, server.ProtocolVersion, cancellationToken, credential: credential).ConfigureAwait(false));
    }

    private static ProblemHttpResult OwnershipProblem(ResourceOwnershipException exception, HttpContext context) =>
        exception.Forbidden
            ? TypedResults.Problem(AgentProblemDetails.PermissionDenied(exception.Message, context))
            : TypedResults.Problem(AgentProblemDetails.Invalid(exception.Message, context));

    private static ProblemHttpResult McpServerNotFound(HttpContext context, string id) =>
        TypedResults.Problem(AgentProblemDetails.NotFound($"MCP server '{id}' was not found.", context));

    private static ProblemHttpResult Forbidden(HttpContext context, string requiredScope) =>
        TypedResults.Problem(AgentProblemDetails.PermissionDenied(
            $"Access denied due to insufficient permissions. Missing required scope: {requiredScope}.", context));

    private static bool HasScope(HttpContext context, string requiredScope) =>
        context.User.Identity?.IsAuthenticated == true;

    private static string RequireTenant(HttpContext context) =>
        AgentEndpointRequestMapper.RequireTenant(context);
}
