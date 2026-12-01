namespace OpenAgent.Capabilities.Email;

/// <summary>SMTP 出站邮件配置；Host 为空时 send_email 工具不可发现。</summary>
public sealed class EmailOptions
{
    public const string SectionName = "Email";

    /// <summary>SMTP 主机；空表示未启用邮件能力。</summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>SMTP 端口；默认 587（STARTTLS）。</summary>
    public int Port { get; set; } = 587;

    public string? Username { get; set; }

    public string? Password { get; set; }

    /// <summary>发件人地址（如 no-reply@example.com）。</summary>
    public string From { get; set; } = string.Empty;

    /// <summary>是否启用 SSL（465 隐式 TLS）；默认 false，587 端口走 STARTTLS 协商。</summary>
    public bool EnableSsl { get; set; }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(From) && Port is > 0 and < 65536;
}

/// <summary>出站邮件请求；收件人已校验非空。</summary>
public sealed record OutboundEmail(
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    string Subject,
    string Body,
    bool IsBodyHtml);

/// <summary>发送实现抽象；单测用替身，生产用 SMTP。</summary>
public interface IEmailSender
{
    /// <summary>发送一封邮件；实现自行处理重试，失败抛异常（工具层转错误信封）。</summary>
    Task SendAsync(OutboundEmail message, CancellationToken cancellationToken = default);
}
