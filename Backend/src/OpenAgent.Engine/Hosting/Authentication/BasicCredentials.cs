using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace OpenAgent.Engine.Hosting.Authentication;

/// <summary>
/// Basic credential validation for the built-in accounts (admin / test),
/// available in any environment. A configured BasicPassword overrides the
/// built-in passwords unless admin has a dedicated BasicAdminPassword.
/// </summary>
internal static class BasicCredentials
{
    private static readonly IReadOnlyDictionary<string, string> Accounts =
        new Dictionary<string, string>(System.StringComparer.Ordinal)
        {
            ["admin"] = "admin",
            ["test"] = "test",
        };

    internal static bool IsKnownAccount(string username) => Accounts.ContainsKey(username);

    /// <summary>
    /// 校验用户名是否为内置账号、密码是否匹配；admin 优先使用单独配置的密码。
    /// </summary>
    internal static bool IsValid(string username, string password, AgentAuthenticationOptions options)
    {
        if (string.IsNullOrWhiteSpace(username)
            || !Accounts.TryGetValue(username, out string? builtInPassword))
        {
            return false;
        }

        string? configured = username == "admin" && !string.IsNullOrWhiteSpace(options.BasicAdminPassword)
            ? options.BasicAdminPassword : options.BasicPassword;
        if (string.IsNullOrWhiteSpace(configured))
        {
            return string.Equals(builtInPassword, password, System.StringComparison.Ordinal);
        }

        byte[] expected = SHA256.HashData(Encoding.UTF8.GetBytes(configured));
        byte[] supplied = SHA256.HashData(Encoding.UTF8.GetBytes(password));
        return CryptographicOperations.FixedTimeEquals(expected, supplied);
    }
}
