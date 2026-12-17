namespace OpenAgent.Engine.Hosting.Authentication;

public enum AgentAuthenticationMode
{
    Basic,
    JwtBearer
}

public sealed class AgentAuthenticationOptions
{
    public AgentAuthenticationMode Mode { get; set; } = AgentAuthenticationMode.Basic;
    public bool EnableKeycloak { get; set; }
    public bool EnableApiKey { get; set; }
    public bool AllowDevelopmentAnonymous { get; set; }
    public string? BasicAdminPassword { get; set; }
    public string? BasicPassword { get; set; }
    public string BasicTenantId { get; set; } = "development";
    public string DevelopmentUserId { get; set; } = "development-user";
    public string DevelopmentTenantId { get; set; } = "development";
    public string? Authority { get; set; }
    /// <summary>
    /// Optional internal OIDC discovery address. This is useful when the public
    /// issuer is reachable by the browser but service-to-service metadata must
    /// use a private Docker or cluster address.
    /// </summary>
    public string? MetadataAddress { get; set; }
    public string? Audience { get; set; }
    public string? ClientId { get; set; }
    // Keep the bound value empty by default. The options binder appends array
    // values to initialized arrays, so setting defaults here would duplicate
    // configured scopes. The authentication endpoint supplies the defaults
    // when no scopes are configured.
    public string[] Scopes { get; set; } = [];
    public bool RequireHttpsMetadata { get; set; } = true;
    public int ClockSkewSeconds { get; set; } = 60;

    /// <summary>
    /// Consecutive login failures for the same username that trigger a
    /// lockout. Defaults to 3. Configure via Authentication__LoginMaxFailures.
    /// </summary>
    public int LoginMaxFailures { get; set; } = 3;

    /// <summary>
    /// Lockout duration in seconds after LoginMaxFailures consecutive
    /// failures. Defaults to 300 (5 minutes). Configure via
    /// Authentication__LoginLockoutSeconds.
    /// </summary>
    public int LoginLockoutSeconds { get; set; } = 300;
}
