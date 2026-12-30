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
public sealed class AgentAccessMiddleware(RequestDelegate next, AgentAccessPolicy policy,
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
        string? One(string name) => principal.FindAll(name).SingleOrDefault()?.Value;
        string? Header(string name) => headers[name].SingleOrDefault();
        var auth = authentication.Value;
        bool service = principal.Identity?.AuthenticationType == "ApiKey";
        bool delegated = policy.IsDelegated(principal);
        bool channelKey = service && (One("scope") ?? "").Split(' ').Contains("channel.sso");
        string? keyAgent = service ? One(AgentClaimTypes.KeyChannelAgent) : null;
        string? keyDomain = service ? One(AgentClaimTypes.KeyChannelDomain) : null;
        string? keyIssuer = service ? One(AgentClaimTypes.KeyChannelIssuer) : null;
        bool managed = keyAgent != null || keyDomain != null || keyIssuer != null;
        if (managed && (!channelKey || string.IsNullOrWhiteSpace(keyAgent) || string.IsNullOrWhiteSpace(keyDomain)
            || string.IsNullOrWhiteSpace(keyIssuer) || keyIssuer != auth.Authority)) return false;
        bool restricted = service && (managed || policy.RestrictServices);
        bool channel = restricted && Header(ContractHeader) == ChannelContract;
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
        if (principal.Claims.Any(c => c.Type.StartsWith("oa.", StringComparison.OrdinalIgnoreCase)
            || (c.Type is "sub" or ClaimTypes.NameIdentifier or ClaimTypes.Name
                && c.Value.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)))) return false;
        if (!delegated && ((!channel && headers.ContainsKey(ContractHeader)) || headers.ContainsKey(ScopeHeader) || headers.ContainsKey(ActorHeader)
            || (policy.Enabled && principal.HasClaim(c => c.Type == "act")))) return false;

        if (!delegated && !restricted)
        {
            if (auth.Mode == AgentAuthenticationMode.JwtBearer && !service
                && principal.Identity is ClaimsIdentity { IsAuthenticated: true } direct
                && !string.IsNullOrWhiteSpace(policy.DirectTenant))
            {
                if (string.IsNullOrWhiteSpace(auth.ClientId) || One("client_id") != auth.ClientId || One("aud") != auth.Audience
                    || One("iss") != auth.Authority || One("act") != null) return false;
                if (TenantIdentityResolver.ResolveClaimsOnly(principal) == null)
                    direct.AddClaim(new("tenant_id", policy.DirectTenant));
                else if (TenantIdentityResolver.ResolveClaimsOnly(principal) != policy.DirectTenant) return false;
                foreach (var c in direct.FindAll("scope").ToArray()) direct.RemoveClaim(c);
                direct.AddClaim(new("oa.direct_scope", string.Join(' ', policy.DirectScopes)));
            }
            if (!chat || !request.HasJsonContentType() || !principal.Identities.Any(i => i.IsAuthenticated)) return true;
            // 旧版仍接受平铺扩展字段。显式范围请求不能降级。
            using var legacy = await ReadAsync(request, strict: false);
            return !legacy.RootElement.EnumerateObject().Any(p =>
                p.Name.Equals("context", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Object
                && p.Value.EnumerateObject().Any(k => k.Name.Equals("scopeId", StringComparison.OrdinalIgnoreCase)
                    || k.Name.Equals("externalContext", StringComparison.OrdinalIgnoreCase)));
        }

        // Router 的 API Key 内部查询仅用于解析服务身份。
        if (restricted && !delegated && !channel && path == "/api/v1/agent/me") return true;
        if (principal.Identity?.IsAuthenticated != true || principal.Identities.Count() != 1
            || (!managed && string.IsNullOrWhiteSpace(policy.Instance))
            || (!lookup && !Regex.IsMatch(path, @"\A/api/v1/agent/(agents|chat(/stream)?|(?:provider/)?conversations(/[a-zA-Z0-9_-]+(/(stream|cancel))?)?|files(/[a-zA-Z0-9_-]+(/(content|download))?)?)\z"))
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
            if (act.RootElement.EnumerateObject().Count() != 1
                || !act.RootElement.TryGetProperty("sub", out var name)
                || string.IsNullOrWhiteSpace(name.GetString()) || name.GetString() != Header(ActorHeader)) return false;
            actor = name.GetString()!;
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
        if (string.IsNullOrWhiteSpace(agent) || (scope != null && !Regex.IsMatch(scope, @"\A[a-zA-Z0-9._~-]{1,128}\z"))) return false;
        if (service && (scope != null || data.Count > 0 || policy.Delegates.Any(r =>
            r.Agent.Equals(agent, StringComparison.OrdinalIgnoreCase)))) return false;
        // A database-bound key must never fall back to another rule for the same service.
        if (managed && keyAgent != agent) return false;
        var rule = managed
            ? new AgentAccessRule { Actor = actor, Tenant = tenant, Agent = agent,
                ChannelDomains = [keyDomain!], ChannelIssuer = keyIssuer! }
            : (delegated ? policy.Delegates : policy.Services).SingleOrDefault(r =>
                r.Actor == actor && r.Tenant == tenant && r.Agent == agent);
        var roles = AgentRoleClaims.Read(principal);
        string[] permissions = (One("scope") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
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
        // Managed keys have a unique, server-generated actor even without a static Instance.
        string instance = managed && string.IsNullOrWhiteSpace(policy.Instance) ? actor : policy.Instance;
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
                        if (agent != null && agent != p.Value.GetString()) return false;
                        agent = p.Value.GetString();
                        break;
                    case "scopeId":
                        if (p.Value.GetString() == null || (scope != null && scope != p.Value.GetString())) return false;
                        scope = p.Value.GetString();
                        break;
                    case "conversationId":
                        if (!Regex.IsMatch(p.Value.GetString() ?? "", @"\A[A-Za-z0-9_-]{1,64}\z")) return false;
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
        && Regex.IsMatch(p.Name, @"\A[a-zA-Z][a-zA-Z0-9_]{0,47}\z")
        && !Regex.IsMatch(p.Name, @"^(sub|tenantId|userId|act|scope|roles?|permissions?|issuer|aud|sourceApp)$", RegexOptions.IgnoreCase)
        && p.Value.GetString() is { Length: <= 512 } value && data.TryAdd(p.Name, value);
}
