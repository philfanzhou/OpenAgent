using System.Net;
using System.Net.Mail;
using Microsoft.Extensions.Options;

namespace OpenAgent.Capabilities.Email;

/// <summary>
/// System.Net.Mail SMTP 发送实现：不引入新 NuGet 依赖（MailKit 不在
/// Directory.Packages.props 中）。SmtpClient 每次发送独立创建，不长期持有连接。
/// </summary>
public sealed class SmtpEmailSender(IOptions<EmailOptions> options) : IEmailSender
{
    public async Task SendAsync(OutboundEmail message, CancellationToken cancellationToken = default)
    {
        EmailOptions settings = options.Value;
        using SmtpClient client = new(settings.Host, settings.Port)
        {
            EnableSsl = settings.EnableSsl,
            // 587 端口 STARTTLS 由 SmtpClient 在协商阶段自动升级，无需额外开关。
            DeliveryMethod = SmtpDeliveryMethod.Network
        };
        if (!string.IsNullOrWhiteSpace(settings.Username) && settings.Password is not null)
        {
            client.Credentials = new NetworkCredential(settings.Username, settings.Password);
        }

        using MailMessage mail = new()
        {
            From = new MailAddress(settings.From),
            Subject = message.Subject,
            Body = message.Body,
            BodyEncoding = System.Text.Encoding.UTF8,
            SubjectEncoding = System.Text.Encoding.UTF8,
            IsBodyHtml = message.IsBodyHtml
        };
        foreach (string recipient in message.To)
        {
            mail.To.Add(recipient);
        }
        foreach (string recipient in message.Cc)
        {
            mail.CC.Add(recipient);
        }

        await client.SendMailAsync(mail, cancellationToken).ConfigureAwait(false);
    }
}
