using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using System.Globalization;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;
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
        group.MapGet("/mcp", ListMcpAsync)
            .WithName("ListMcpServers")
            .WithTags(AdminMcpTag);

        group.MapGet("/mcp/{id}", GetMcpAsync)
            .WithName("GetMcpServer")
            .WithTags(AdminMcpTag);

        group.MapPut("/mcp/{id}", SaveMcpAsync)
            .WithName("SaveMcpServer")
            .WithTags(AdminMcpTag);

        group.MapDelete("/mcp/{id}", DeleteMcpAsync)
            .WithName("DeleteMcpServer")
            .WithTags(AdminMcpTag);

        group.MapPost("/mcp/test-connection", TestMcpAsync)
            .WithName("TestMcpConnection")
            .WithTags(AdminMcpTag);
    }

    private static async Task<Results<Ok<IReadOnlyList<McpServerConfig>>, ProblemHttpResult>> ListMcpAsync(
        [FromServices] McpProfileManagementService mcpProfiles,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!HasScope(context, AgentConfigReadScope))
            return Forbidden(context, AgentConfigReadScope);
        IReadOnlyList<McpServerConfig> servers = await mcpProfiles
            .ListAsync(RequireTenant(context), cancellationToken).ConfigureAwait(false);
        IReadOnlyList<McpServerConfig> redacted = servers
            .Select(ConfigurationRedactor.RedactMcpServer).ToList();
        return TypedResults.Ok(redacted);
    }

    private static async Task<Results<Ok<McpServerConfig>, ProblemHttpResult>> GetMcpAsync(
        [FromServices] McpProfileManagementService mcpProfiles,
        string id,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!HasScope(context, AgentConfigReadScope))
            return Forbidden(context, AgentConfigReadScope);
        McpServerConfig? server = await mcpProfiles
            .GetAsync(id, RequireTenant(context), cancellationToken).ConfigureAwait(false);
        return server == null
            ? McpServerNotFound(context, id)
            : TypedResults.Ok(ConfigurationRedactor.RedactMcpServer(server));
    }

    private static async Task<Results<Ok<McpServerConfig>, ProblemHttpResult>> SaveMcpAsync(
        string id,
        [FromBody] McpServerConfig server,
        [FromServices] McpProfileManagementService mcpProfiles,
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
        McpServerConfig saved = await mcpProfiles
            .SaveAsync(server, RequireTenant(context), cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(ConfigurationRedactor.RedactMcpServer(saved));
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteMcpAsync(
        string id,
        [FromServices] McpProfileManagementService mcpProfiles,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!HasScope(context, AgentConfigWriteScope))
            return Forbidden(context, AgentConfigWriteScope);
        return await mcpProfiles.DeleteAsync(id, RequireTenant(context), cancellationToken).ConfigureAwait(false)
            ? TypedResults.NoContent()
            : McpServerNotFound(context, id);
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

        return TypedResults.Ok(await McpConnectionDiagnostic.TestAsync(
            endpoint, server.Type, server.ProtocolVersion, cancellationToken).ConfigureAwait(false));
    }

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
