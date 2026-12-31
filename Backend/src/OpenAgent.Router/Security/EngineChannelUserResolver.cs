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
        var channel = await AskEngineAsync(request =>
        {
            request.Headers.Add("X-Agent-Id", agent);
            request.Headers.Add(AgentAccessPolicy.ContractHeader, AgentAccessPolicy.ChannelContract);
            request.Headers.Add(AgentAccessPolicy.ChannelEmailHeader, email);
        }, ct).ConfigureAwait(false);
        // The channel contract only resolves for the same tenant and issuer the Router asked about.
        return channel?.TenantId == tenant && channel.Identity?.Issuer == issuer ? channel : null;
    }

    public Task<ChannelUser?> ResolveLoginAsync(string username, CancellationToken ct) =>
        AskEngineAsync(request => request.Headers.Add(AgentAccessPolicy.OnBehalfOfHeader, username), ct);

    // Both contracts are answered by the Engine's /current-roles lookup with the caller's own credentials.
    private async Task<ChannelUser?> AskEngineAsync(Action<HttpRequestMessage> decorate, CancellationToken ct)
    {
        var context = accessor.HttpContext;
        string? endpoint = routes.GetTargetEndpoint("chat");
        if (context == null || string.IsNullOrWhiteSpace(endpoint)) return null;

        string? token = context.Request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(token)) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{endpoint.TrimEnd('/')}/api/v1/agent/current-roles");
        request.Headers.TryAddWithoutValidation("Authorization", token);
        decorate(request);
        using var response = await clients.CreateClient("PlatformRoles").SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized)
            return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ChannelUser>(ct).ConfigureAwait(false);
    }
}
