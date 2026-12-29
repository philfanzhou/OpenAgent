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
    private const string AdminMcpTag = "Admin MCP";

    internal static void MapMcpConfigurationEndpoints(this RouteGroupBuilder parent)
    {
        var group = parent.MapGroup("/mcp").AddEndpointFilter(LimitToAgentAsync);
        group.MapGet("/{id}/tools", McpToolEndpoints.ListAsync);
        group.MapPut("/{id}/tools", McpToolEndpoints.SetAsync);
        group.MapPost("/{id}/tools/test", McpToolEndpoints.TestAsync);
        group.MapGet("", ListMcpAsync)
            .WithName("ListMcpServers")
            .WithTags(AdminMcpTag);

        group.MapGet("/{id}", GetMcpAsync)
            .WithName("GetMcpServer")
            .WithTags(AdminMcpTag);

        group.MapPut("/{id}", SaveMcpAsync)
            .WithName("SaveMcpServer")
            .WithTags(AdminMcpTag);

        group.MapPut("/{id}/agents", SetMcpAgentsAsync)
            .WithName("SetMcpServerAgents")
            .WithTags(AdminMcpTag);

        group.MapDelete("/{id}", DeleteMcpAsync)
            .WithName("DeleteMcpServer")
            .WithTags(AdminMcpTag);

        group.MapPost("/test-connection", TestMcpAsync)
            .WithName("TestMcpConnection")
            .WithTags(AdminMcpTag);
    }

    // 同一用户可管理多个 Agent。指定 Agent 后，整个 MCP 请求（含工具和诊断）
    // 只能看见通用配置和包含该 Agent 的配置。
    private static async ValueTask<object?> LimitToAgentAsync(
        EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        if (context.Request.Query.ContainsKey("agentId"))
        {
            var scope = await AgentAccess.ScopeAsync(context,
                context.RequestServices.GetRequiredService<ResourceOwnership>(),
                context.RequestServices.GetRequiredService<IRoleAccessStore>(), context.RequestAborted).ConfigureAwait(false);
            if (!AgentAccess.TrySelectAgent(context, scope, out var selected))
                return TypedResults.Problem(AgentProblemDetails.NotFound("指定的 Agent 不存在或不可用。", context));
            if (HttpMethods.IsDelete(context.Request.Method) || (HttpMethods.IsPut(context.Request.Method)
                && invocation.Arguments.Any(arg => arg is McpServerConfig or AgentOwnershipRequest)))
                return TypedResults.Problem(AgentProblemDetails.Invalid("请在 MCP 配置中修改资源和可用范围。", context));
            context.Features.Set(selected);
        }
        return await next(invocation).ConfigureAwait(false);
    }

    private static async Task<Results<Ok<IReadOnlyList<McpServerView>>, ProblemHttpResult>> ListMcpAsync(
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        AccessScope scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<McpServerView> servers = await ownership
            .ListMcpAsync(RequireTenant(context), scope, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(servers);
    }

    private static async Task<Results<Ok<McpServerView>, ProblemHttpResult>> GetMcpAsync(
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        string id,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        AccessScope scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
        McpServerView? server = await ownership
            .GetMcpAsync(RequireTenant(context), id, scope, cancellationToken).ConfigureAwait(false);
        return server == null
            ? McpServerNotFound(context, id)
            : TypedResults.Ok(server);
    }

    private static async Task<Results<Ok<McpServerView>, ProblemHttpResult>> SaveMcpAsync(
        string id,
        [FromBody] McpServerConfig server,
        [FromQuery] bool? expectedExists,
        [FromQuery] bool? createOnly,
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(server.Name))
            return TypedResults.Problem(AgentProblemDetails.Invalid("MCP requires an id and name.", context));
        if (string.IsNullOrWhiteSpace(server.Url))
            return TypedResults.Problem(AgentProblemDetails.Invalid("MCP requires a URL.", context));
        if (!McpServerName.IsValid(id))
            return TypedResults.Problem(AgentProblemDetails.Invalid(McpServerName.Requirements, context));
        if (createOnly.HasValue && createOnly == expectedExists)
            return TypedResults.Problem(AgentProblemDetails.Invalid("写入条件冲突。", context));
        if (createOnly == false) server.Revision ??= Guid.Empty;
        server.Name = id;
        // 定义保存不管理工具启停：新 server 从全启用开始，已有 server 的停用列表由仓储保留。
        server.DisabledTools = [];
        try
        {
            AccessScope scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
            McpServerView? saved = await ownership
                .SaveMcpAsync(RequireTenant(context), server, scope, cancellationToken,
                    context.RequestServices.GetService<IAgentSecretResolver>(), expectedExists ?? !createOnly).ConfigureAwait(false);
            // 已存在但对当前用户不可见的 server 与不存在同样返回 404。
            return saved == null
                ? McpServerNotFound(context, id)
                : TypedResults.Ok(saved);
        }
        catch (ResourceOwnershipException exception)
        {
            return OwnershipProblem(exception, context);
        }
    }

    private static async Task<Results<Ok<McpServerView>, ProblemHttpResult>> SetMcpAgentsAsync(
        string id,
        [FromQuery] Guid? revision,
        [FromBody] AgentOwnershipRequest request,
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            AccessScope scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
            var saved = await ownership.SetMcpAgentsAsync(RequireTenant(context), id, request.AgentIds, scope,
                cancellationToken, revision).ConfigureAwait(false);
            if (saved == null) return McpServerNotFound(context, id);
            return TypedResults.Ok(saved);
        }
        catch (ResourceOwnershipException exception)
        {
            return OwnershipProblem(exception, context);
        }
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteMcpAsync(
        string id,
        [FromQuery] Guid? revision,
        [FromServices] ResourceOwnership ownership,
        [FromServices] IRoleAccessStore roles,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            AccessScope scope = await AgentAccess.ScopeAsync(context, ownership, roles, cancellationToken).ConfigureAwait(false);
            bool deleted = await ownership
                .DeleteMcpAsync(RequireTenant(context), id, scope, cancellationToken, revision).ConfigureAwait(false);
            return deleted ? TypedResults.NoContent() : McpServerNotFound(context, id);
        }
        catch (ResourceOwnershipException exception)
        {
            return OwnershipProblem(exception, context);
        }
    }

    private static async Task<Results<Ok<McpConnectionTestResult>, ProblemHttpResult>> TestMcpAsync(
        [FromBody] McpServerConfig server,
        [FromServices] IConfiguration configuration,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        string tenant = RequireTenant(context);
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
        if (!string.IsNullOrWhiteSpace(server.Name))
        {
            existing = await context.RequestServices.GetRequiredService<IMcpConfigRepository>()
                .GetCurrentAsync(tenant, server.Name, cancellationToken).ConfigureAwait(false);
            if (existing != null)
            {
                var ownership = context.RequestServices.GetRequiredService<ResourceOwnership>();
                var scope = await AgentAccess.ScopeAsync(context, ownership,
                    context.RequestServices.GetRequiredService<IRoleAccessStore>(), cancellationToken).ConfigureAwait(false);
                var owners = await ownership.VisibleMcpOwnersAsync(tenant, existing, scope, cancellationToken).ConfigureAwait(false);
                if (owners == null) return McpServerNotFound(context, server.Name);
            }
        }
        // 草稿只有显式选用原认证方式时才可复用已有凭据。
        if (ResourceOwnership.PrepareToken(server, server.TokenHeader == null ? null : existing) is { } issue)
            return TypedResults.Problem(AgentProblemDetails.Invalid(issue, context));
        McpCredential? credential = null;
        if (server.TokenHeader != null)
        {
            credential = string.IsNullOrEmpty(server.Token)
                ? await McpToolEndpoints.CredentialAsync(context, existing!, cancellationToken).ConfigureAwait(false)
                : new McpCredential(server.TokenHeader, server.Token);
        }
        int? timeoutSeconds = configuration.GetValue<int?>("Mcp:ConnectionTestTimeoutSeconds");
        TimeSpan? timeout = timeoutSeconds is > 0 ? TimeSpan.FromSeconds(timeoutSeconds.Value) : null;
        return TypedResults.Ok(await McpConnectionDiagnostic.TestAsync(
            endpoint, server.Type, server.ProtocolVersion, cancellationToken, credential: credential, timeout: timeout).ConfigureAwait(false));
    }

    private static ProblemHttpResult OwnershipProblem(ResourceOwnershipException exception, HttpContext context) =>
        TypedResults.Problem(exception switch
        {
            { Conflict: true } => AgentProblemDetails.Conflict(exception.Message, context),
            { Forbidden: true } => AgentProblemDetails.PermissionDenied(exception.Message, context),
            _ => AgentProblemDetails.Invalid(exception.Message, context)
        });

    private static ProblemHttpResult McpServerNotFound(HttpContext context, string id) =>
        TypedResults.Problem(AgentProblemDetails.NotFound($"MCP server '{id}' was not found.", context));

    private static string RequireTenant(HttpContext context) =>
        AgentEndpointRequestMapper.RequireTenant(context);
}
