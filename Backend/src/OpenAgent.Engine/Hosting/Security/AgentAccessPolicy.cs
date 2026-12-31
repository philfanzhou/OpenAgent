using System.Security.Cryptography;
using System.Text.Json;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Engine.Hosting.Security;

public sealed class AgentAccessRule
{
    public string Agent { get; set; } = "";
    public string Actor { get; set; } = "";
    public string Tenant { get; set; } = "";
    public string Role { get; set; } = "";
    public string Scope { get; set; } = "required";
    public string[] ChannelDomains { get; set; } = [];
    public string ChannelIssuer { get; set; } = "";
    public string[] ModelKeys { get; set; } = [];
}

public sealed class AgentAccessPolicy : IAgentAccessBoundary
{
    public const string ChannelEmailHeader = "X-OpenAgent-Channel-Email";
    public const string ChannelOwnerHeader = "X-OpenAgent-Channel-Owner";
    public const string ContractHeader = "X-OpenAgent-Contract";
    public const string ChannelContract = "channel-v1";
    /// <summary>SSO login name of the user a platform API key request is made for.</summary>
    public const string OnBehalfOfHeader = "X-OpenAgent-On-Behalf-Of";
    internal const string Prefix = "oa1_";
    internal const string ScopeHeader = "X-OpenAgent-Scope-Id";
    internal const string ActorHeader = "X-OpenAgent-Verified-Client";
    internal const string AgentHeader = "X-Agent-Id";
    public bool Enabled { get; set; }
    public string Instance { get; set; } = "";
    public string Audience { get; set; } = "";
    public string Issuer { get; set; } = "";
    public string DirectTenant { get; set; } = "";
    public string[] DirectScopes { get; set; } = [];
    public string[] TrustedPeers { get; set; } = [];
    public AgentAccessRule[] Delegates { get; set; } = [];
    public bool RestrictServices { get; set; }
    public AgentAccessRule[] Services { get; set; } = [];

    internal bool IsDelegated(System.Security.Claims.ClaimsPrincipal principal) =>
        Enabled && !string.IsNullOrWhiteSpace(Audience) && principal.HasClaim("aud", Audience);

    public bool Allows(IAgentUserContext user, string agentId)
    {
        if (user.UserId.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            return user.Claims.TryGetValue(AgentClaimTypes.Agent, out var bound) && bound == agentId;
        return !Delegates.Any(rule => rule.Agent.Equals(agentId, StringComparison.OrdinalIgnoreCase))
            && !(RestrictServices && user.Claims.ContainsKey(AgentClaimTypes.Service));
    }

    public static string Owner(params string[] parts) =>
        Prefix + Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)));

    public static void CopyBoundary(IAgentUserContext user, HttpRequestMessage request)
    {
        if (!user.UserId.StartsWith(Prefix, StringComparison.Ordinal)) return;
        if (user.Claims.ContainsKey(AgentClaimTypes.Channel))
        {
            foreach (var header in new[] { ContractHeader, ChannelEmailHeader, ChannelOwnerHeader, AgentHeader })
                request.Headers.Remove(header);
            request.Headers.Add(ContractHeader, ChannelContract);
            request.Headers.Add(ChannelEmailHeader, user.Email);
            request.Headers.Add(ChannelOwnerHeader, user.UserId);
            request.Headers.Add(AgentHeader, user.Claims[AgentClaimTypes.Agent]);
            return;
        }
        foreach (var (key, header) in new[] { (AgentClaimTypes.Scope, ScopeHeader), (AgentClaimTypes.Actor, ActorHeader), (AgentClaimTypes.Agent, AgentHeader) })
            if (user.Claims.TryGetValue(key, out var value) && value.Length > 0)
            {
                request.Headers.Remove(header);
                request.Headers.Add(header, value);
            }
    }
}
