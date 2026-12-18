using OpenAgent.Router.Models;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Router.Security;

internal sealed class EngineRoleReader(IHttpClientFactory clients, IRouteTable routes)
{
    private Task<string[]>? _lookup;

    // Scoped per HTTP request. Only ACLs that specify roles need a lookup.
    public Task<string[]> ReadAsync(HttpContext context, IAgentUserContext user, CancellationToken ct) =>
        _lookup ??= LoadAsync(context, user, ct);

    private async Task<string[]> LoadAsync(HttpContext context, IAgentUserContext user, CancellationToken ct)
    {
        if (!user.IsAuthenticated || string.IsNullOrEmpty(user.TenantId)
            || !System.Net.Http.Headers.AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var auth))
            return [];
        string? endpoint = routes.GetTargetEndpoint("chat");
        if (string.IsNullOrWhiteSpace(endpoint)) throw Unavailable();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{endpoint.TrimEnd('/')}/api/v1/agent/current-roles");
        request.Headers.Authorization = auth;
        try
        {
            using var response = await clients.CreateClient("PlatformRoles").SendAsync(request, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<Assignment>(ct).ConfigureAwait(false);
            if (result == null || result.TenantId != user.TenantId || result.UserId != user.UserId || result.Roles == null)
                throw Unavailable();
            return result.Roles;
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or NotSupportedException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw Unavailable();
        }
    }

    private sealed record Assignment(string TenantId, string UserId, string[] Roles);

    private static AgentRoutingException Unavailable() => new(StatusCodes.Status503ServiceUnavailable,
        RouterErrorCodes.AgentAuthorizationUnavailable, "Agent authorization is temporarily unavailable");
}
