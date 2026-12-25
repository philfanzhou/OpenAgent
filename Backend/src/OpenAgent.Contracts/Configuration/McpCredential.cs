namespace OpenAgent.Contracts.Configuration;

/// <summary>仅用于发送请求，不进入配置响应或诊断文本。</summary>
public sealed class McpCredential
{
    public string Header { get; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string Value { get; }

    public McpCredential(string header, string token)
    {
        if (header is not ("Authorization" or "X-API-Key") || !IsValid(token))
            throw new ArgumentException("MCP Token 或认证方式无效。");
        Header = header;
        Value = header == "Authorization" ? "Bearer " + token : token;
    }

    public static bool IsValid(string value) =>
        value.Length is > 0 and <= 8192 && value.All(c => c is >= '!' and <= '~');
}
