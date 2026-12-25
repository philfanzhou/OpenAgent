using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using OpenAgent.Application.Capabilities.Mcp;
using OpenAgent.Contracts.Approvals;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Config;
using OpenAgent.Engine.Host.Middleware;

namespace OpenAgent.Engine.Host.Endpoints.Admin.Mcp;

internal static class McpToolEndpoints
{
    internal sealed record Selection(string Name, bool Enabled, Guid? Revision = null);
    internal sealed record Trial(string Name, string AgentId, JsonElement Arguments, string? ApprovalId, bool? Confirm, Guid? Revision = null);

    private static async Task<AccessScope> ScopeAsync(HttpContext context, CancellationToken ct) =>
        await AgentAccess.ScopeAsync(context,
            context.RequestServices.GetRequiredService<ResourceOwnership>(),
            context.RequestServices.GetRequiredService<IRoleAccessStore>(), ct).ConfigureAwait(false);

    internal static Task<McpCredential?> CredentialAsync(HttpContext context, McpServerConfig server, CancellationToken ct) =>
        server.ResolveCredentialAsync(context.RequestServices.GetService<IAgentSecretResolver>(),
            AgentEndpointRequestMapper.RequireTenant(context), ct);

    internal static async Task<McpServerConfig?> ServerAsync(HttpContext context, string id, CancellationToken ct)
    {
        string tenant = AgentEndpointRequestMapper.RequireTenant(context);
        var stored = await context.RequestServices.GetRequiredService<IMcpConfigRepository>()
            .GetCurrentAsync(tenant, id, ct).ConfigureAwait(false);
        if (stored == null || (!string.IsNullOrEmpty(stored.TenantId) && stored.TenantId != tenant)) return null;
        var server = await context.RequestServices.GetRequiredService<ResourceOwnership>()
            .VisibleMcpAsync(tenant, stored, await ScopeAsync(context, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        return server?.Name == id && Uri.TryCreate(server.Url, UriKind.Absolute, out Uri? uri)
            && uri.Scheme is "http" or "https" ? server : null;
    }

    // 与运行时同一规则：通用对所有 Agent 可用，专属只对列出的 Agent，未归类沿用旧绑定。
    private static bool Available(McpServerConfig server, AgentConfigEntity agent, string tenant) =>
        agent.TenantId == tenant
        && AgentOwnership.IsAvailable(server, agent.AgentId,
            agent.Config.Mcp.EnabledServerIds.Contains(server.Name, StringComparer.OrdinalIgnoreCase));

    internal static bool Supported(McpServerConfig server, string name, IReadOnlyList<McpToolDefinition> tools) =>
        McpServerName.IsValid(server.Name) && !string.IsNullOrEmpty(name)
        && name.Length + server.Name.Length <= 55 && McpServerName.RuntimeName(name) == name
        && tools.Any(item => item.Name == name)
        && tools.Count(item => McpServerName.RuntimeName(item.Name) == name) == 1;

    internal static JsonNode? Schema(JsonElement value)
    {
        // Never return examples, defaults, free-form descriptions or remote extension fields.
        if (value.ValueKind != JsonValueKind.Object) return null;
        JsonObject result = [];
        if (value.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String)
            result["type"] = type.GetString();
        if (value.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
            result["required"] = JsonNode.Parse(required.GetRawText());
        if (value.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
        {
            JsonObject fields = [];
            foreach (var property in properties.EnumerateObject()) fields[property.Name] = Schema(property.Value);
            result["properties"] = fields;
        }
        if (value.TryGetProperty("items", out var items)) result["items"] = Schema(items);
        return result;
    }

    internal static async Task<IResult> ListAsync(string id, HttpContext context, [FromServices] IAgentConfigRepository agents, CancellationToken ct)
    {
        var server = await ServerAsync(context, id, ct).ConfigureAwait(false);
        if (server is null) return Results.NotFound();
        string tenant = AgentEndpointRequestMapper.RequireTenant(context);
        // 只列出调用方有权限、且按归属可以使用这个 server 的 Agent。
        AccessScope scope = await ScopeAsync(context, ct).ConfigureAwait(false);
        var bound = (await agents.ListAsync(tenant, ct).ConfigureAwait(false))
            .Where(agent => scope.Accessible.Contains(agent.AgentId) && Available(server, agent, tenant))
            .Select(agent => new { agent.AgentId, agent.Name }).ToArray();
        var catalog = await McpConnectionDiagnostic.TestAsync(new(server.Url), server.Type, server.ProtocolVersion, ct,
            credential: await CredentialAsync(context, server, ct).ConfigureAwait(false)).ConfigureAwait(false);
        if (!catalog.Success) return Results.Problem(catalog.Error, statusCode: 502);
        return Results.Ok(new
        {
            agents = bound, serverId = id, server.Revision, piSupported = server.Type == McpServerType.Http,
            tools = catalog.Tools.Select(tool => new
            {
                tool.Name, inputSchema = Schema(tool.InputSchema), supported = Supported(server, tool.Name, catalog.Tools),
                enabled = !server.DisabledTools.Contains(tool.Name, StringComparer.Ordinal)
            })
        });
    }

    internal static async Task<IResult> SetAsync(string id, [FromBody] Selection selection, HttpContext context,
        [FromServices] IMcpConfigRepository repository, CancellationToken ct)
    {
        var server = await ServerAsync(context, id, ct).ConfigureAwait(false);
        if (server is null) return Results.NotFound();
        if (selection.Revision != null && selection.Revision != server.Revision) return Results.Conflict();
        var catalog = await McpConnectionDiagnostic.TestAsync(new(server.Url), server.Type, server.ProtocolVersion, ct,
            credential: await CredentialAsync(context, server, ct).ConfigureAwait(false)).ConfigureAwait(false);
        if (!catalog.Success) return Results.Problem(catalog.Error, statusCode: 502);
        if (!Supported(server, selection.Name, catalog.Tools)) return Results.BadRequest();
        return await repository.SetToolAsync(AgentEndpointRequestMapper.RequireTenant(context), server,
            selection.Name, selection.Enabled, ct).ConfigureAwait(false) ? Results.NoContent() : Results.Conflict();
    }

    internal static async Task<IResult> TestAsync(string id, [FromBody] Trial trial, HttpContext context,
        [FromServices] IAgentConfigRepository agents, [FromServices] IMcpTrialAuthorization authorization,
        [FromServices] IToolApprovalStore approvals, CancellationToken ct)
    {
        if (trial.Arguments.ValueKind != JsonValueKind.Object || trial.Arguments.GetRawText().Length > 16384
            || string.IsNullOrWhiteSpace(trial.Name) || trial.Name.Length > 128 || string.IsNullOrWhiteSpace(trial.AgentId))
            return Results.BadRequest();
        string tenant = AgentEndpointRequestMapper.RequireTenant(context);
        var user = context.GetAgentRequest().User;
        AccessScope scope = await ScopeAsync(context, ct).ConfigureAwait(false);
        var server = await ServerAsync(context, id, ct).ConfigureAwait(false);
        var agent = await agents.GetAsync(tenant, trial.AgentId, ct).ConfigureAwait(false);
        if (server is null || agent is null || !scope.Accessible.Contains(agent.AgentId)
            || !Available(server, agent, tenant) || server.DisabledTools.Contains(trial.Name))
            return Results.NotFound();
        if (trial.Revision != null && trial.Revision != server.Revision) return Results.Conflict();
        if (!await authorization.CanInvokeAsync(user, trial.AgentId, id, trial.Name, ct).ConfigureAwait(false))
            return Results.Forbid();

        // Bind the user's approval to this exact configuration, name and input. Never persist arguments.
        string hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { server, trial.Name, trial.AgentId, trial.Arguments })));
        if (trial.ApprovalId is null && trial.Confirm is null)
        {
            var catalog = await McpConnectionDiagnostic.TestAsync(new(server.Url), server.Type, server.ProtocolVersion, ct,
                credential: await CredentialAsync(context, server, ct).ConfigureAwait(false)).ConfigureAwait(false);
            if (!catalog.Success) return Results.Problem(catalog.Error, statusCode: 502);
            if (!Supported(server, trial.Name, catalog.Tools)) return Results.BadRequest();
            var now = DateTimeOffset.UtcNow;
            var pending = await approvals.CreateAsync(new()
            {
                ApprovalId = Guid.NewGuid().ToString("N"), TenantId = tenant, UserId = user.UserId,
                ConversationId = "mcp-test-" + Guid.NewGuid().ToString("N"), TurnId = "mcp-test",
                CallId = hash, ToolName = trial.Name, CreatedAt = now, ExpiresAt = now.AddMinutes(2),
                PreviewJson = JsonSerializer.Serialize(new { server = id, trial.AgentId, trial.Name })
            }, ct).ConfigureAwait(false);
            return Results.Ok(new { pending.ApprovalId, pending.ExpiresAt });
        }
        if (trial.ApprovalId is null || trial.Confirm is null) return Results.BadRequest();
        var record = await approvals.GetAsync(tenant, trial.ApprovalId, ct).ConfigureAwait(false);
        if (record is null || record.UserId != user.UserId || record.TurnId != "mcp-test" || record.CallId != hash)
            return Results.NotFound();
        var next = record.ExpiresAt <= DateTimeOffset.UtcNow ? ToolApprovalState.Timeout :
            trial.Confirm.Value ? ToolApprovalState.Approved : ToolApprovalState.Denied;
        if (await approvals.TransitionAsync(tenant, record.ApprovalId, ToolApprovalState.Pending, next,
            user.UserId, ct).ConfigureAwait(false) is null || next == ToolApprovalState.Timeout)
            return Results.Conflict();
        if (next == ToolApprovalState.Denied) return Results.NoContent();

        var invocation = new McpConnectionDiagnostic.ToolInvocation(server, trial.Name, trial.Arguments);
        McpConnectionTestResult result;
        try
        {
            result = await McpConnectionDiagnostic.TestAsync(new(server.Url), server.Type, server.ProtocolVersion, ct,
                invocation, await CredentialAsync(context, server, ct).ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch
        {
            await approvals.MarkExecutionAsync(tenant, record.ApprovalId, ToolApprovalExecutionState.Failed,
                "MCP trial interrupted.", CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        await approvals.MarkExecutionAsync(tenant, record.ApprovalId, result.Success
            ? ToolApprovalExecutionState.Executed : ToolApprovalExecutionState.Failed, result.Error, CancellationToken.None).ConfigureAwait(false);
        // No untrusted output or upstream exception text crosses the endpoint.
        return Results.Ok(new { result.Success, result.LatencyMs, invocation.Blocks, result.Error });
    }
}
