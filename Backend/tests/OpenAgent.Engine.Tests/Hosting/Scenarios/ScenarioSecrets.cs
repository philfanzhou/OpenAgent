using OpenAgent.Contracts.Configuration;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>
/// 进程内租户密钥解析器：以 v1. 引用登记密文引用（如 MCP server 凭据），明文原样返回。
/// 只替换密钥存储，不改变引用解析规则。
/// </summary>
internal sealed class ScenarioSecrets : IAgentSecretResolver
{
    private readonly Dictionary<(string TenantId, string Reference), string> _secrets = new();

    /// <summary>登记一条受保护引用，返回可在配置里使用的引用名。</summary>
    internal string Protect(string tenantId, string value)
    {
        string reference = "v1." + Guid.NewGuid().ToString("N");
        _secrets[(tenantId, reference)] = value;
        return reference;
    }

    public Task<string> ProtectAsync(string tenantId, string value, CancellationToken cancellationToken = default) =>
        Task.FromResult(Protect(tenantId, value));

    public Task<string?> ResolveAsync(string tenantId, string reference, CancellationToken cancellationToken = default) =>
        Task.FromResult(_secrets.TryGetValue((tenantId, reference), out string? value)
            ? value
            // 未登记的引用视为明文（存量配置与测试模型 Key），与平台的明文透传约定一致。
            : reference.StartsWith("v1.", StringComparison.Ordinal) ? null : reference);
}
