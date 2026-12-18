using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Engine.Hosting.Security;

/// <summary>
/// 基于 <see cref="IHttpContextAccessor"/> 的懒解析实现。
/// 从当前 HTTP 请求的 <see cref="ClaimsPrincipal"/> 读取用户身份，
/// 无需中间件预填充，认证中间件执行后即可访问。
/// </summary>
internal sealed class HttpCurrentUserContext : ICurrentUserContext, ICurrentUserContextInitializer
{
    private readonly IHttpContextAccessor _accessor;
    private IAgentUserContext? _executionUser;

    public HttpCurrentUserContext(IHttpContextAccessor accessor) => _accessor = accessor;

    private ClaimsPrincipal? Principal => _accessor.HttpContext?.User;

    public void Initialize(IAgentUserContext user)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (_executionUser != null) throw new InvalidOperationException("Execution identity is already initialized.");
        _executionUser = user;
    }

    private IAgentUserContext? Current =>
        _executionUser ?? _accessor.HttpContext?.Features.Get<IAgentUserContext>();

    public string UserId => Current?.UserId ?? (Principal is { } principal ? RequestIdentity.Subject(principal) : string.Empty);

    public string? TenantId => Current is { } user ? user.TenantId
        : Principal is { } principal ? TenantIdentityResolver.ResolveClaimsOnly(principal) : null;

    public bool IsAuthenticated => Current?.IsAuthenticated ?? Principal?.Identity?.IsAuthenticated ?? false;

    public IReadOnlyList<string> Roles => Current?.Roles ?? [];

    public bool IsInRole(string role) =>
        Roles.Contains(role, StringComparer.OrdinalIgnoreCase);
}
