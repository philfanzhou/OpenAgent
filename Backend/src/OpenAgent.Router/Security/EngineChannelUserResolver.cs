using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Hosting.Security;

namespace OpenAgent.Router.Security;

/// <summary>Use the authenticated Engine to resolve platform roles before Router ACL evaluation.</summary>
internal sealed class EngineChannelUserResolver(
    IHttpClientFactory clients, IRouteTable routes, IHttpContextAccessor accessor) : IChannelUserResolver
{
    public async Task<ChannelUser?> ResolveAsync(
        string tenant, string issuer, string email, string agent, CancellationToken ct)
    {
        var context = accessor.HttpContext;
        string? endpoint = routes.GetTargetEndpoint("chat");
        if (context == null || string.IsNullOrWhiteSpace(endpoint)) return null;

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{endpoint.TrimEnd('/')}/api/v1/agent/current-roles");
        request.Headers.Add("Authorization", context.Request.Headers.Authorization.ToString());
        request.Headers.Add("X-Agent-Id", agent);
        request.Headers.Add(AgentAccessPolicy.ContractHeader, AgentAccessPolicy.ChannelContract);
        request.Headers.Add(AgentAccessPolicy.ChannelEmailHeader, email);
        using var response = await clients.CreateClient("PlatformRoles").SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized)
            return null;
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<ChannelUser>(ct).ConfigureAwait(false);
        return result?.TenantId == tenant && result.Identity?.Issuer == issuer ? result : null;
    }
}
