using System.Text.RegularExpressions;

namespace OpenAgent.Engine.Hosting.Security;

/// <summary>Optional bounds on channel.sso in the ordinary API key's space-separated scopes.</summary>
internal sealed record ChannelScopes(string Agent, string Domain)
{
    internal const string Permission = "channel.sso";
    private const string AgentPrefix = "channel.agent:";
    private const string DomainPrefix = "channel.domain:";

    // No bounds means the existing static Services rules are required for channel.sso.
    // A partial or malformed pair must never fall back to the static rules.
    internal static bool TryRead(string[] scopes, out ChannelScopes? bounds)
    {
        bounds = null;
        string? agent = null;
        string? domain = null;
        foreach (string scope in scopes)
        {
            if (!scope.StartsWith("channel.agent", StringComparison.OrdinalIgnoreCase)
                && !scope.StartsWith("channel.domain", StringComparison.OrdinalIgnoreCase)) continue;
            if (scope.StartsWith(AgentPrefix, StringComparison.Ordinal) && agent == null)
                agent = scope[AgentPrefix.Length..];
            else if (scope.StartsWith(DomainPrefix, StringComparison.Ordinal) && domain == null)
                domain = scope[DomainPrefix.Length..].ToLowerInvariant();
            else return false;
        }

        if (agent == null && domain == null) return true;
        if (!scopes.Contains(Permission) || agent == null || domain is not { Length: <= 253 }
            || !Regex.IsMatch(agent, @"\A[a-zA-Z0-9_][a-zA-Z0-9_.:-]{0,127}\z")
            || !Regex.IsMatch(domain, @"\A(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9][a-z0-9-]{0,62}\z"))
            return false;
        bounds = new(agent, domain);
        return true;
    }
}
