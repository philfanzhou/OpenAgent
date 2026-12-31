using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Hosting.Authentication;
using static OpenAgent.Engine.Hosting.Security.AgentAccessPolicy;

namespace OpenAgent.Engine.Hosting.Security;

/// <summary>认证完成后、缓存和用户上下文建立前，在 Router 和 Engine 各自执行。</summary>
public sealed partial class AgentAccessMiddleware(RequestDelegate next, AgentAccessPolicy policy,
    IOptions<AgentAuthenticationOptions> authentication,
    ILogger<AgentAccessMiddleware> logger)
{
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false, MaxDepth = 12 };

    public async Task InvokeAsync(HttpContext http)
    {
        bool allowed;
        try { allowed = await BindAsync(http); }
        catch (JsonException) { allowed = false; }
        catch (InvalidOperationException) { allowed = false; }
        if (!allowed)
        {
            logger.LogWarning("Agent access denied. Trace {TraceId}", http.TraceIdentifier);
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        await next(http);
    }

    private async Task<bool> BindAsync(HttpContext http)
    {
        var principal = http.User;
        var request = http.Request;
        var headers = request.Headers;
        string path = request.Path.Value?.TrimEnd('/') ?? "";
        string? One(string name)
        {
            string? found = null;
            bool seen = false;
            foreach (Claim c in principal.Claims)
            {
                if (string.Equals(c.Type, name, StringComparison.OrdinalIgnoreCase))
                {
                    if (seen) throw new InvalidOperationException("Sequence contains more than one value.");
                    seen = true;
                    found = c.Value;
                }
            }
            return found;
        }
        string? Header(string name) => headers[name].SingleOrDefault();
        var auth = authentication.Value;
        bool service = principal.Identity?.AuthenticationType == "ApiKey";
        bool delegated = policy.IsDelegated(principal);
        string[] permissions = service || delegated
            ? (One("scope") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries) : [];
        ChannelScopes? bounds = null;
        if (service && !ChannelScopes.TryRead(permissions, out bounds)) return false;
        bool restricted = service && (policy.RestrictServices || bounds != null);
        bool channel = restricted && Header(ContractHeader) == ChannelContract;
        bool channelKey = service && permissions.Contains(ChannelScopes.Permission);
        // Only the ordinary platform API key may speak for a user; never a delegated token, a restricted
        // service key, or a channel request.
        if (headers.ContainsKey(OnBehalfOfHeader) && (!service || delegated || restricted)) return false;
        bool lookup = channel && path == "/api/v1/agent/current-roles" && HttpMethods.IsGet(request.Method);
        bool catalog = channel && path == "/api/v1/agent/agents" && HttpMethods.IsGet(request.Method);
        if (!channel && (headers.ContainsKey(ChannelEmailHeader) || headers.ContainsKey(ChannelOwnerHeader))) return false;
        if (channelKey != channel && !(channelKey && path == "/api/v1/agent/me" && HttpMethods.IsGet(request.Method)))
            return false;
        if (channel && (delegated || auth.Mode != AgentAuthenticationMode.JwtBearer
            || (!catalog && !lookup && !headers.ContainsKey(ChannelOwnerHeader)))) return false;
        bool chat = path.Equals("/api/v1/agent/chat", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/api/v1/agent/chat/stream", StringComparison.OrdinalIgnoreCase);
        if (headers.Authorization.Count > 1) return false;
        foreach (Claim c in principal.Claims)
        {
            if (c.Type.StartsWith("oa.", StringComparison.OrdinalIgnoreCase)
                || (c.Type is "sub" or ClaimTypes.NameIdentifier or ClaimTypes.Name
                    && c.Value.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }
        if (!delegated && ((!channel && headers.ContainsKey(ContractHeader)) || headers.ContainsKey(ScopeHeader) || headers.ContainsKey(ActorHeader)
            || (policy.Enabled && principal.HasClaim(c => c.Type == "act")))) return false;

        if (!delegated && !restricted)
        {
            if (service && Header(OnBehalfOfHeader) is { } login)
                return await BindOnBehalfOfAsync(http, login, One(ClaimTypes.NameIdentifier), permissions);
            if (auth.Mode == AgentAuthenticationMode.JwtBearer && !service
                && principal.Identity is ClaimsIdentity { IsAuthenticated: true } direct
                && !string.IsNullOrWhiteSpace(policy.DirectTenant))
            {
                if (string.IsNullOrWhiteSpace(auth.ClientId) || One("client_id") != auth.ClientId || One("aud") != auth.Audience
                    || One("iss") != auth.Authority || One("act") != null) return false;
                string? claimTenant = TenantIdentityResolver.ResolveClaimsOnly(principal);
                if (claimTenant == null)
                    direct.AddClaim(new("tenant_id", policy.DirectTenant));
                else if (claimTenant != policy.DirectTenant) return false;
                foreach (var c in direct.FindAll("scope").ToArray()) direct.RemoveClaim(c);
                direct.AddClaim(new("oa.direct_scope", string.Join(' ', policy.DirectScopes)));
            }
            if (!chat || !request.HasJsonContentType() || !principal.Identities.Any(i => i.IsAuthenticated)) return true;
            // 旧版仍接受平铺扩展字段。显式范围请求不能降级。
            using var legacy = await ReadAsync(request, strict: false);
            foreach (JsonProperty p in legacy.RootElement.EnumerateObject())
            {
                if (!p.Name.Equals("context", StringComparison.OrdinalIgnoreCase) || p.Value.ValueKind != JsonValueKind.Object)
                    continue;
                foreach (JsonProperty k in p.Value.EnumerateObject())
                {
                    if (k.Name.Equals("scopeId", StringComparison.OrdinalIgnoreCase)
                        || k.Name.Equals("externalContext", StringComparison.OrdinalIgnoreCase)) return false;
                }
            }
            return true;
        }

        // Router 的 API Key 内部查询仅用于解析服务身份。
        if (restricted && !delegated && !channel && path == "/api/v1/agent/me") return true;
        if (principal.Identity?.IsAuthenticated != true || principal.Identities.Count() != 1
            || ((bounds == null || policy.RestrictServices) && string.IsNullOrWhiteSpace(policy.Instance))
            || (!lookup && !RestrictedPathRegex().IsMatch(path))
            || path.Equals("/api/v1/agent/files/shares", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/api/v1/agent/files/object", StringComparison.OrdinalIgnoreCase)
            || headers.ContainsKey("X-OpenAgent-Llm-Profile-Id") || headers.ContainsKey("X-Gina-Agent-Id")) return false;
        string? subject = service ? One(ClaimTypes.NameIdentifier) : One("sub");
        string? tenant = TenantIdentityResolver.Resolve(principal, headers);
        if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(tenant)) return false;
        string actor = subject;
        string issuer = "api-key";
        if (delegated)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (service || auth.Mode != AgentAuthenticationMode.JwtBearer
                || !Uri.TryCreate(policy.Issuer, UriKind.Absolute, out var uri) || uri.Scheme != "https"
                || policy.Issuer != One("iss") || policy.Issuer != auth.Authority
                || string.Equals(policy.Audience.TrimEnd('/'), auth.Audience?.TrimEnd('/'), StringComparison.Ordinal)
                || One("aud") != policy.Audience || string.IsNullOrWhiteSpace(One("jti"))
                || !long.TryParse(One("iat"), out long issued) || issued > now + 10
                || !long.TryParse(One("exp"), out long exp) || exp <= now || exp <= issued || exp - issued > 300
                || http.Connection.RemoteIpAddress is not { } peer
                || !policy.TrustedPeers.Contains(peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4().ToString() : peer.ToString()))
                return false;
            using var act = JsonDocument.Parse(One("act") ?? "null", Strict);
            int actPropertyCount = 0;
            foreach (JsonProperty _ in act.RootElement.EnumerateObject())
            {
                if (++actPropertyCount > 1) break;
            }
            if (actPropertyCount != 1 || !act.RootElement.TryGetProperty("sub", out JsonElement name)) return false;
            string? actSubject = name.GetString();
            if (string.IsNullOrWhiteSpace(actSubject) || actSubject != Header(ActorHeader)) return false;
            actor = actSubject;
            if (One("client_id") is string client && client != actor) return false;
            issuer = policy.Issuer;
        }
        string? agent = Header(AgentHeader);
        string? scope = Header(ScopeHeader);
        Dictionary<string, string> data = new(StringComparer.OrdinalIgnoreCase);
        if (chat)
        {
            if (!request.HasJsonContentType()) return false;
            using var body = await ReadAsync(request, strict: true);
            if (!ReadContext(body.RootElement, ref agent, ref scope, data)) return false;
        }
        if (string.IsNullOrWhiteSpace(agent) || (scope != null && !ScopeRegex().IsMatch(scope))) return false;
        if (service && (scope != null || data.Count > 0 || policy.Delegates.Any(r =>
            r.Agent.Equals(agent, StringComparison.OrdinalIgnoreCase)))) return false;
        var rule = (delegated ? policy.Delegates : policy.Services).SingleOrDefault(r =>
            r.Actor == actor && r.Tenant == tenant && r.Agent == agent);
        if (bounds != null)
        {
            if (agent != bounds.Agent || string.IsNullOrWhiteSpace(auth.Authority)) return false;
            // Global service restrictions remain an additional ceiling, never bypassed by scopes.
            if (policy.RestrictServices && (rule?.ChannelIssuer != auth.Authority
                || !rule.ChannelDomains.Contains(bounds.Domain, StringComparer.OrdinalIgnoreCase))) return false;
            rule = new AgentAccessRule { Actor = actor, Tenant = tenant, Agent = agent,
                ChannelIssuer = auth.Authority, ChannelDomains = [bounds.Domain] };
        }
        var roles = AgentRoleClaims.Read(principal);
        if (rule == null || !permissions.Contains("agent.execute") || !permissions.Contains("model.invoke")
            || (service && !lookup && !chat && !path.EndsWith("/agents", StringComparison.Ordinal)
                && !path.Contains("/provider/conversations/", StringComparison.Ordinal)
                && !permissions.Contains(path.Contains("/files", StringComparison.Ordinal)
                    ? (HttpMethods.IsGet(request.Method) ? "file.read" : "file.write")
                    : (HttpMethods.IsGet(request.Method) ? "conversation.read" : "conversation.write")))
            || roles.Contains("Admin", StringComparer.OrdinalIgnoreCase)
            || (delegated && (string.IsNullOrWhiteSpace(rule.Role) || !roles.Contains(rule.Role)
                || !(rule.Scope switch { "required" => scope != null, "optional" => true, "disabled" => scope == null, _ => false })))
            || data.Any(p => !rule.ModelKeys.Contains(p.Key)) || (data.Count > 0 && scope == null)) return false;

        string kind = delegated ? "delegated" : "service";
        string? email = null;
        ChannelUser? employee = null;
        if (channel)
        {
            email = Header(ChannelEmailHeader)?.Trim().ToLowerInvariant();
            if (email is not { Length: > 0 and <= 256 }
                || !Regex.IsMatch(email, @"\A[a-z0-9._%+-]+@[a-z0-9.-]+\z")
                || !rule.ChannelDomains.Contains(email.Split('@')[1], StringComparer.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(rule.ChannelIssuer)
                || permissions.Contains("agent.admin", StringComparer.OrdinalIgnoreCase)) return false;

            var resolver = http.RequestServices.GetRequiredService<IChannelUserResolver>();
            employee = await resolver.ResolveAsync(tenant, rule.ChannelIssuer, email, agent, http.RequestAborted)
                .ConfigureAwait(false);
            if (employee?.TenantId != tenant || employee.Identity.Issuer != rule.ChannelIssuer
                || string.IsNullOrWhiteSpace(employee.Identity.Subject)) return false;
            kind = "channel";
            issuer = employee.Identity.Issuer;
            subject = employee.Identity.Subject;
        }
        else if (rule.ChannelDomains.Length > 0 || rule.ChannelIssuer.Length > 0) return false;
        string instance = string.IsNullOrWhiteSpace(policy.Instance) ? actor : policy.Instance;
        string owner = Owner(instance, issuer, tenant, kind, actor, subject, agent, scope ?? "");
        if (employee != null)
        {
            // Pin the account across Router, Engine, follow-up calls and delayed delivery.
            if (headers.ContainsKey(ChannelOwnerHeader) && Header(ChannelOwnerHeader) != owner)
                return false;
            http.Features.Set(employee);
            if (catalog) http.Response.Headers[ChannelOwnerHeader] = owner;
        }
        var identity = new ClaimsIdentity(channel ? "delegated" : kind);
        identity.AddClaim(new("sub", owner));
        identity.AddClaim(new(ClaimTypes.NameIdentifier, owner));
        identity.AddClaim(new(AgentClaimTypes.Subject, subject));
        identity.AddClaim(new(AgentClaimTypes.Agent, agent));
        identity.AddClaim(new("tenant_id", tenant));
        identity.AddClaim(new("scope", delegated ? "agent.execute model.invoke" : string.Join(' ', permissions)));
        if (employee != null)
        {
            identity.AddClaim(new(AgentClaimTypes.Actor, actor));
            identity.AddClaim(new(AgentClaimTypes.Channel, "true"));
            identity.AddClaim(new("email", email!));
            if (employee.Role != null) identity.AddClaim(new("role", employee.Role));
        }
        else if (delegated)
        {
            identity.AddClaim(new(AgentClaimTypes.Actor, actor));
            identity.AddClaim(new(AgentClaimTypes.Expires, One("exp")!));
            identity.AddClaim(new("role", rule.Role));
        }
        else identity.AddClaim(new(AgentClaimTypes.Service, actor));
        if (scope != null) identity.AddClaim(new(AgentClaimTypes.Scope, scope));
        http.User = new(identity);
        http.Items[AgentClaimTypes.Scope] = scope;
        http.Items[AgentClaimTypes.Context] = data;
        headers[AgentHeader] = agent;
        if (scope != null) headers[ScopeHeader] = scope;
        if (!channel && http.Request.Headers.TryGetValue(ContractHeader, out var version) && version != "1") return false;
        http.Response.Headers.CacheControl = "private, no-store";
        logger.LogInformation("Agent access granted for {Kind} {Source} {Agent} {Partition} {TraceId}",
            kind, rule.Actor, rule.Agent, owner[..20], http.TraceIdentifier);
        Activity.Current?.SetTag("agent.source", rule.Actor).SetTag("agent.principal_type", kind)
            .SetTag("agent.partition", owner[..20]).SetTag("agent.authorized", true);
        return true;
    }

    /// <summary>
    /// The platform has one API key; the request names the SSO user it is made for. The request then runs
    /// as that user: the user's tenant, the user's own id (so conversations land in their history), and
    /// the ordinary per-user agent policy decide which agents may run. The key's scopes remain the ceiling.
    /// The login is self-declared: this identifies a user, it does not prove one.
    /// </summary>
    private async Task<bool> BindOnBehalfOfAsync(HttpContext http, string login, string? actor, string[] permissions)
    {
        login = login.Trim();
        if (login.Length == 0 || !LoginRegex().IsMatch(login) || string.IsNullOrWhiteSpace(actor)) return false;
        var resolver = http.RequestServices.GetRequiredService<IChannelUserResolver>();
        ChannelUser? user = await resolver.ResolveLoginAsync(login, http.RequestAborted).ConfigureAwait(false);
        if (user is null || string.IsNullOrWhiteSpace(user.TenantId) || string.IsNullOrWhiteSpace(user.Identity.Subject)) return false;

        string subject = user.Identity.Subject;
        ClaimsIdentity identity = new("delegated");
        identity.AddClaim(new("sub", subject));
        identity.AddClaim(new(ClaimTypes.NameIdentifier, subject));
        identity.AddClaim(new(AgentClaimTypes.Subject, subject));
        identity.AddClaim(new("username", login));
        identity.AddClaim(new("tenant_id", user.TenantId));
        identity.AddClaim(new("scope", string.Join(' ', permissions)));
        identity.AddClaim(new(AgentClaimTypes.Actor, actor));
        if (user.Role != null) identity.AddClaim(new("role", user.Role));
        http.Features.Set(user);
        http.User = new(identity);
        http.Response.Headers.CacheControl = "private, no-store";
        logger.LogInformation("Agent access granted for on-behalf {Source} {Tenant} {TraceId}",
            actor, user.TenantId, http.TraceIdentifier);
        Activity.Current?.SetTag("agent.source", actor).SetTag("agent.principal_type", "on-behalf")
            .SetTag("agent.authorized", true);
        return true;
    }

    private static async Task<JsonDocument> ReadAsync(HttpRequest request, bool strict)
    {
        request.EnableBuffering();
        try { return await JsonDocument.ParseAsync(request.Body, strict ? Strict : default, request.HttpContext.RequestAborted); }
        finally { request.Body.Position = 0; }
    }

    private static bool ReadContext(JsonElement root, ref string? agent, ref string? scope, Dictionary<string, string> data)
    {
        foreach (var field in root.EnumerateObject())
        {
            if (field.Name is "message" or "fileIds") continue;
            if (field.Name != "context") return false;
            foreach (var p in field.Value.EnumerateObject())
            {
                switch (p.Name)
                {
                    case "agentId":
                        string? agentValue = p.Value.GetString();
                        if (agent != null && agent != agentValue) return false;
                        agent = agentValue;
                        break;
                    case "scopeId":
                        string? scopeValue = p.Value.GetString();
                        if (scopeValue == null || (scope != null && scope != scopeValue)) return false;
                        scope = scopeValue;
                        break;
                    case "conversationId":
                        if (!ConversationIdRegex().IsMatch(p.Value.GetString() ?? "")) return false;
                        break;
                    case "externalContext":
                        foreach (var item in p.Value.EnumerateObject())
                            if (!Add(data, item)) return false;
                        break;
                    default:
                        if (!Add(data, p)) return false;
                        break;
                }
            }
        }
        return data.Count <= 16 && JsonSerializer.SerializeToUtf8Bytes(data).Length <= 4096;
    }

    private static bool Add(Dictionary<string, string> data, JsonProperty p) =>
        !ChatRequestContext.IsReservedKey(p.Name)
        && KeyRegex().IsMatch(p.Name)
        && !ReservedKeyRegex().IsMatch(p.Name)
        && p.Value.GetString() is { Length: <= 512 } value && data.TryAdd(p.Name, value);

    [GeneratedRegex(@"\A/api/v1/agent/(agents|chat(/stream)?|(?:provider/)?conversations(/[a-zA-Z0-9_-]+(/(stream|cancel))?)?|files(/[a-zA-Z0-9_-]+(/(content|download))?)?)\z")]
    private static partial Regex RestrictedPathRegex();

    [GeneratedRegex(@"\A[a-zA-Z0-9._~-]{1,128}\z")]
    private static partial Regex ScopeRegex();

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\z")]
    private static partial Regex ConversationIdRegex();

    // SSO login names: plain, domain\user or user@domain. No whitespace or control characters.
    [GeneratedRegex(@"\A[A-Za-z0-9._%+@\\-]{1,128}\z")]
    private static partial Regex LoginRegex();

    [GeneratedRegex(@"\A[a-zA-Z][a-zA-Z0-9_]{0,47}\z")]
    private static partial Regex KeyRegex();

    [GeneratedRegex(@"^(sub|tenantId|userId|act|scope|roles?|permissions?|issuer|aud|sourceApp)$", RegexOptions.IgnoreCase)]
    private static partial Regex ReservedKeyRegex();
}
