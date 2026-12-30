namespace OpenAgent.Contracts.Security;

/// <summary>
/// The <c>oa.*</c> claim and <see cref="Microsoft.AspNetCore.Http.HttpContext.Items"/> keys this
/// platform uses to carry a delegated identity. They gate authorization decisions in several
/// projects, so a typo in any one copy would silently fail open or closed; every use goes
/// through these constants instead of a string literal.
/// </summary>
public static class AgentClaimTypes
{
    /// <summary>The agent a delegated identity is bound to.</summary>
    public const string Agent = "oa.agent";
    /// <summary>The end user on whose behalf a service acts.</summary>
    public const string Actor = "oa.actor";
    /// <summary>Present (value "true") when the request arrived over a user-facing channel.</summary>
    public const string Channel = "oa.channel";
    // Only meaningful on a database-authenticated API key. Forwarded by Engine /me to Router.
    public const string KeyChannelAgent = "key_channel_agent";
    public const string KeyChannelDomain = "key_channel_domain";
    public const string KeyChannelIssuer = "key_channel_issuer";
    /// <summary>Caller-supplied external context (also used as an <c>HttpContext.Items</c> key).</summary>
    public const string Context = "oa.context";
    /// <summary>Delegation expiry, as Unix seconds.</summary>
    public const string Expires = "oa.expires";
    /// <summary>The service identity when no end user is involved.</summary>
    public const string Service = "oa.service";
    /// <summary>Conversation / scope identifier (also used as an <c>HttpContext.Items</c> key).</summary>
    public const string Scope = "oa.scope";
    /// <summary>The authenticated subject.</summary>
    public const string Subject = "oa.subject";
}
