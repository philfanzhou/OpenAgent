using System.Net.Mail;
using System.Text.Json;
using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Capabilities.Email;

/// <summary>
/// send_email 内置工具：声明需审批动作（CapabilityDefinition.Approval），
/// 执行前由平台审批闭环拦截；未配置 SMTP 时不进入工具目录。
/// </summary>
internal sealed class EmailCapabilitySource(
    IEmailSender sender,
    IOptions<EmailOptions> options) : ICapabilitySource
{
    private const string InvalidArguments = "invalid_arguments";
    private const string SendFailed = "email_send_failed";

    private const int MaxRecipients = 50;
    private const int MaxSubjectLength = 998;
    private const int MaxBodyLength = 1_000_000;

    private const string Name = "send_email";
    private const string Description =
        "Send an email from the platform's configured sender address to one or more recipients. "
        + "Every call requires explicit human approval before it is sent: the user sees the recipients, "
        + "subject and full body in an approval card and must click approve. "
        + "Do not use it when the user merely asks you to draft text — show the draft in the conversation instead. "
        + "If the call fails, check the addresses and retry once; repeated failures mean the mail server is unavailable.";

    private const string ParametersJsonSchema =
        """{"type":"object","properties":{"to":{"type":"array","items":{"type":"string","description":"Recipient email address"},"minItems":1,"maxItems":50,"description":"Primary recipients (To)"},"cc":{"type":"array","items":{"type":"string"},"maxItems":50,"description":"Optional carbon-copy recipients"},"subject":{"type":"string","description":"Email subject line"},"body":{"type":"string","description":"Plain-text email body"},"isBodyHtml":{"type":"boolean","description":"Whether the body is HTML; default false (plain text)"}},"required":["to","subject","body"],"additionalProperties":false}""";

    public Task<IReadOnlyList<CapabilityDefinition>> DiscoverAsync(
        string agentId,
        AgentConfig config,
        IAgentUserContext user,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<CapabilityDefinition> definitions = options.Value.IsConfigured
            ?
            [
                new CapabilityDefinition(
                    Name,
                    Description,
                    ParametersJsonSchema,
                    AgentResourceType.Tool,
                    "email",
                    SendAsync,
                    Concurrency: ToolConcurrency.Exclusive,
                    Approval: new ToolApprovalPolicy
                    {
                        Action = "发送邮件",
                        BuildPreview = BuildPreview
                    })
            ]
            : [];
        return Task.FromResult(definitions);
    }

    /// <summary>审批预览：完整收件人/抄送/主题/正文；邮件参数本身即用户可见内容，无需再脱敏。</summary>
    internal static string BuildPreview(IReadOnlyDictionary<string, object?> arguments)
    {
        return JsonSerializer.Serialize(new
        {
            to = ReadAddresses(arguments, "to"),
            cc = ReadAddresses(arguments, "cc"),
            subject = ReadString(arguments, "subject") ?? string.Empty,
            body = ReadString(arguments, "body") ?? string.Empty,
            isBodyHtml = ReadBoolean(arguments, "isBodyHtml")
        });
    }

    private async Task<ToolResult> SendAsync(
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> to = ReadAddresses(arguments, "to");
        IReadOnlyList<string> cc = ReadAddresses(arguments, "cc");
        string? subject = ReadString(arguments, "subject");
        string? body = ReadString(arguments, "body");
        if (to.Count == 0)
        {
            return ToolResult.Error("'to' must contain at least one valid email address.", InvalidArguments);
        }
        if (to.Count > MaxRecipients || cc.Count > MaxRecipients)
        {
            return ToolResult.Error($"At most {MaxRecipients} recipients are allowed per field.", InvalidArguments);
        }
        if (string.IsNullOrWhiteSpace(subject))
        {
            return ToolResult.Error("'subject' is a required argument.", InvalidArguments);
        }
        if (subject.Length > MaxSubjectLength)
        {
            return ToolResult.Error($"'subject' must not exceed {MaxSubjectLength} characters.", InvalidArguments);
        }
        if (string.IsNullOrWhiteSpace(body))
        {
            return ToolResult.Error("'body' is a required argument.", InvalidArguments);
        }
        if (body.Length > MaxBodyLength)
        {
            return ToolResult.Error($"'body' must not exceed {MaxBodyLength} characters.", InvalidArguments);
        }

        OutboundEmail message = new(to, cc, subject, body, ReadBoolean(arguments, "isBodyHtml"));
        try
        {
            await sender.SendAsync(message, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Serialize(new
            {
                delivered = true,
                to,
                cc,
                subject
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // 异常细节可能包含服务器地址/凭据状态；只回稳定错误码与可行动提示。
            return ToolResult.Error(
                "The mail server rejected or failed to deliver the message.",
                SendFailed,
                hint: "Verify the addresses, then retry once; if it fails again the mail server is unavailable.");
        }
    }

    private static string? ReadString(IReadOnlyDictionary<string, object?> arguments, string name) =>
        arguments.TryGetValue(name, out object? value)
            ? value is JsonElement { ValueKind: JsonValueKind.String } element ? element.GetString() : value?.ToString()
            : null;

    private static bool ReadBoolean(IReadOnlyDictionary<string, object?> arguments, string name) =>
        arguments.TryGetValue(name, out object? value)
            && value is JsonElement { ValueKind: JsonValueKind.True or JsonValueKind.False } element
            && element.GetBoolean();

    private static IReadOnlyList<string> ReadAddresses(IReadOnlyDictionary<string, object?> arguments, string name)
    {
        if (!arguments.TryGetValue(name, out object? value) || value is null)
        {
            return [];
        }
        IEnumerable<string?>? values = value switch
        {
            JsonElement { ValueKind: JsonValueKind.Array } element => element.EnumerateArray()
                .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : null),
            IEnumerable<string> strings => strings,
            IEnumerable<object?> objects => objects.Select(item => item?.ToString()),
            _ => null
        };
        return values?
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(IsAddress)
            .ToArray() ?? [];
    }

    private static bool IsAddress(string candidate) =>
        MailAddress.TryCreate(candidate, out _);
}
